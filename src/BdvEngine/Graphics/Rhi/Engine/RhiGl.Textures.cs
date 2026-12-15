using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace BdvEngine.Rhi;

// [webgpu] GL texture objects, samplers, framebuffers and renderbuffers on the RHI (see RhiGl.cs).
public sealed partial class RhiGl
{
    /// <summary>A GL texture object: a GpuTexture (allocated by the first TexImage), GL's sampler state, and caches of the
    /// views used as attachments. 2D, 2D array, cube and buffer textures.</summary>
    internal sealed class GlTex
    {
        public readonly uint Name;
        public TextureTarget Target;   // Texture2D / Texture2DArray / TextureCubeMap / Texture3D / TextureBuffer (0 = unbound yet)
        public GpuTexture? Gpu;
        public GpuFormat Format;
        public InternalFormat GlFormat;
        public int Width, Height, Layers = 1;
        /// <summary>Bumped when the GpuTexture is replaced (views and resolved framebuffers re-resolve).</summary>
        public int Version;
        public long UsedSerial;
        public bool HasMips;
        // sampler state (GL defaults)
        public TextureWrapMode WrapS = TextureWrapMode.Repeat, WrapT = TextureWrapMode.Repeat, WrapR = TextureWrapMode.Repeat;
        public TextureMinFilter MinFilter = TextureMinFilter.NearestMipmapLinear;
        public TextureMagFilter MagFilter = TextureMagFilter.Linear;
        public int BaseLevel, MaxLevel = 1000;
        public float MinLod = -1000, MaxLod = 1000, LodBias, Anisotropy = 1;
        public bool CompareRef;
        public DepthFunction CompareFunc = DepthFunction.Lequal;
        /// <summary>[materials] Allocated with storage usage too (compute shaders write it: environment-probe prefilter).</summary>
        public bool Storage;
        public GpuSampler? Sampler;
        public GlBuf? TexBuffer;
        private readonly Dictionary<(int level, int layer), GpuTextureView> _views = new();
        public GlTex(uint name)
        {
            Name = name;
        }

        public GpuTextureView? View => Gpu?.View;

        public GpuTextureView AttachmentView(int level, int layer)
        {
            if (_views.TryGetValue((level, layer), out var v))
                return v;
            v = Gpu!.CreateView(TextureDimension.D2, level, 1, layer, 1);
            _views[(level, layer)] = v;
            return v;
        }

        public void Replace(RhiGl gl, GpuTexture? t)
        {
            foreach (var v in _views.Values)
                gl.Bury(v);
            _views.Clear();
            gl.Bury(Gpu);
            Gpu = t;
            Version++;
            Sampler = null;
        }

        public void Free()
        {
            foreach (var v in _views.Values)
                v.Dispose();
            _views.Clear();
            Gpu?.Dispose();
            Gpu = null;
        }
    }

    private readonly Dictionary<uint, GlTex?> _textures = new();
    private uint _nextTexture = 1;
    private int _activeUnit;
    private readonly GlTex?[] _unitTex = new GlTex?[32];
    private int _maxUnit = -1;

    // [webgpu] wave 2 2d: GL drivers recycle deleted texture names (lowest first), and code ends up relying on it — Netherreign's
    // title menu re-creates its overlord stage texture while its <img> keeps the disposed Texture, whose name GL hands straight
    // to the new one; with names never reused the stale name read the 1×1 white fallback (an opaque white panel).
    private readonly SortedSet<uint> _freeTextureNames = new();

    public uint GenTexture()
    {
        CheckThread();   // [malleus-perf] guard
        uint n;
        while (true)
        {
            if (_freeTextureNames.Count == 0)
            {
                n = _nextTexture++;
                break;
            }
            n = _freeTextureNames.Min;
            _freeTextureNames.Remove(n);
            if (!_textures.ContainsKey(n))
                break;   // re-bound since its delete (GL compat): in use again
        }
        _textures[n] = new GlTex(n);
        return n;
    }

    public void DeleteTexture(uint name)
    {
        if (name == 0 || !_textures.TryGetValue(name, out var t) || t == null)
            return;
        if (TextureTrace.On)
            TextureTrace.Log($"rhi delete name {name}", stack: true);   // [malleus-treebug]
        _textures.Remove(name);
        _freeTextureNames.Add(name);
        for (int i = 0; i < _unitTex.Length; i++)
        if (ReferenceEquals(_unitTex[i], t))
        {
            _unitTex[i] = null;
            Units.Unset(i);
        }
        t.Replace(this, null);
        GpuDupes.Forget(true, name);   // [malleus-perf3]
    }

    internal GlTex? Tex(uint name) => name != 0 && _textures.TryGetValue(name, out var t) ? t : null;

    /// <summary>The GpuTexture behind GL texture <paramref name="name"/> (null before its first TexImage).</summary>
    public GpuTexture? TextureOf(uint name) => Tex(name)?.Gpu;

    /// <summary>The sampler GL texture <paramref name="name"/>'s parameters describe.</summary>
    public GpuSampler? SamplerOf(uint name) => Tex(name) is { Gpu: not null } t ? SamplerFor(t) : null;

    public void ActiveTexture(TextureUnit unit) => _activeUnit = Math.Clamp((int)unit - (int)TextureUnit.Texture0, 0, 31);

    public void BindTexture(TextureTarget target, uint name)
    {
        int u = _activeUnit;
        if (name == 0)
        {
            if (_unitTex[u] != null)
            {
                _unitTex[u] = null;
                Units.Unset(u);
            }
            return;
        }
        var t = Tex(name);
        if (t == null)
        {
            t = new GlTex(name);
            _textures[name] = t;
        }
        if (t.Target == 0)
            t.Target = target;
        _unitTex[u] = t;
        if (u > _maxUnit)
            _maxUnit = u;
    }

    private GlTex? BoundTex(TextureTarget target)
    {
        var t = _unitTex[_activeUnit];
        if (t == null)
            WarnOnce("tex-unbound-" + target, $"texture call on {target} with no texture bound");
        return t;
    }

    /// <summary>Before a draw: sync GL's units into the RHI unit table and mark what the draw reads. [wave 3 perf]
    /// <paramref name="mask"/>: the units the bound program reads (<see cref="Shaders.GpuGlslProgram.UnitMask"/>) — only those
    /// (was: every unit up to the highest ever bound, often 16 per draw).</summary>
    private void MarkUnitsUsed(uint mask = uint.MaxValue)
    {
        mask &= _maxUnit >= 31 ? uint.MaxValue : (1u << (_maxUnit + 1)) - 1;
        while (mask != 0)
        {
            int u = System.Numerics.BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            var t = _unitTex[u];
            if (t == null)
                continue;
            if (t.TexBuffer is { } tb)
            {
                Units.SetBuffer(u, tb.Gpu, tb.Base, tb.Size);
                tb.UsedSerial = Serial;
                continue;
            }
            if (t.Gpu == null)
            {
                Units.Unset(u);
                continue;
            }
            Units.Set(u, t.Gpu.View, SamplerFor(t));
            t.UsedSerial = Serial;
        }
    }


    // ── specification ───────────────────────────────────────────────────────────────────────────────────────────────

    private static bool IsCubeFace(TextureTarget t) => t >= TextureTarget.TextureCubeMapPositiveX && t <= TextureTarget.TextureCubeMapNegativeZ;

    internal static GpuFormat MapFormat(InternalFormat f, out int channels)
    {
        channels = 4;
        switch (f)
        {
            case InternalFormat.Rgba:
            case InternalFormat.Rgba8:
                return GpuFormat.Rgba8Unorm;
            case InternalFormat.Rgb:
            case InternalFormat.Rgb8:
                channels = 4;
                return GpuFormat.Rgba8Unorm;
            case InternalFormat.Srgb8Alpha8:
            case InternalFormat.SrgbAlpha:
                return GpuFormat.Rgba8UnormSrgb;
            case InternalFormat.Srgb8:
            case InternalFormat.Srgb:
                return GpuFormat.Rgba8UnormSrgb;
            case InternalFormat.R8:
            case InternalFormat.Red:
                channels = 1;
                return GpuFormat.R8Unorm;
            case InternalFormat.RG8:
            case InternalFormat.RG:
                channels = 2;
                return GpuFormat.RG8Unorm;
            case InternalFormat.R16f:
                channels = 1;
                return GpuFormat.R16Float;
            case InternalFormat.RG16f:
                channels = 2;
                return GpuFormat.RG16Float;
            case InternalFormat.Rgb16f:
            case InternalFormat.Rgba16f:
                return GpuFormat.Rgba16Float;
            case InternalFormat.R32f:
                channels = 1;
                return GpuFormat.R32Float;
            case InternalFormat.RG32f:
                channels = 2;
                return GpuFormat.RG32Float;
            case InternalFormat.Rgb32f:
            case InternalFormat.Rgba32f:
                return GpuFormat.Rgba32Float;
            case InternalFormat.R32ui:
                channels = 1;
                return GpuFormat.R32Uint;
            case InternalFormat.R32i:
                channels = 1;
                return GpuFormat.R32Sint;
            case InternalFormat.Rgba32ui:
                return GpuFormat.Rgba32Uint;
            case InternalFormat.Rgb10A2:
                return GpuFormat.Rgb10A2Unorm;
            case InternalFormat.R11fG11fB10f:
                return GpuFormat.RG11B10Ufloat;
            case InternalFormat.DepthComponent:
            case InternalFormat.DepthComponent16:
            case InternalFormat.DepthComponent24:
            case InternalFormat.DepthComponent32:
            case InternalFormat.DepthComponent32f:
                channels = 1;
                return GpuFormat.Depth32Float;
            case InternalFormat.Depth24Stencil8:
            case InternalFormat.DepthStencil:
                channels = 1;
                return GpuFormat.Depth24PlusStencil8;
            default:
                return GpuFormat.Undefined;
        }
    }

    private static int FullMips(int w, int h)
    {
        int n = 1;
        while ((w > 1 || h > 1) && n < 16)
        {
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
            n++;
        }
        return n;
    }

    private TextureUsage UsageFor(GpuFormat f) => FormatInfo.IsDepth(f)
        // [wave 3] Depth32Float / Depth16 can be copy destinations (whole-subresource texture copies: the static shadow cache)
        ? TextureUsage.RenderTarget | TextureUsage.Sampled | TextureUsage.CopySrc | (f is GpuFormat.Depth32Float or GpuFormat.Depth16Unorm ? TextureUsage.CopyDst : 0)
        : TextureUsage.RenderTarget | TextureUsage.Sampled | TextureUsage.CopySrc | TextureUsage.CopyDst;

    /// <summary>(Re)allocate storage when the size / format / layer count of level 0 changes; keep it otherwise (GL
    /// respecification of the same image only replaces texels).</summary>
    private void Allocate(GlTex t, TextureTarget target, InternalFormat ifmt, int w, int h, int layers, int mips)
    {
        var fmt = MapFormat(ifmt, out _);
        if (fmt == GpuFormat.Undefined)
        {
            WarnOnce("ifmt-" + ifmt, $"texture format {ifmt} is not supported on WebGPU: stored as RGBA8");
            fmt = GpuFormat.Rgba8Unorm;
        }
        var dim = target switch
        {
            TextureTarget.Texture2DArray => TextureDimension.D2Array,
            TextureTarget.Texture3D => TextureDimension.D3,
            TextureTarget.TextureCubeMap => TextureDimension.Cube,
            TextureTarget.TextureCubeMapArray => TextureDimension.CubeArray,   // [shadows] point-light shadow cubes
            _ when IsCubeFace(target) => TextureDimension.Cube,
            _ => TextureDimension.D2,
        };
        if (dim == TextureDimension.Cube)
            layers = 6;
        if (t.Gpu != null && t.Width == w && t.Height == h && t.Format == fmt && t.Layers == layers && t.Gpu.Dimension == dim && t.Gpu.MipLevels >= mips)
            return;
        if (t.Gpu != null && t.UsedSerial == Serial && _enc != null)
        { /* the open encoder still reads the old image: new storage is fine */
        }
        var tex = Device.CreateTexture(new TextureDesc
        {
            Width = w,
            Height = h,
            DepthOrLayers = layers,
            MipLevels = Math.Max(1, mips),
            Format = fmt,
            Dimension = dim,
            SampleCount = 1,
            Usage = UsageFor(fmt) | (t.Storage ? TextureUsage.Storage : 0),
            Label = "gltex" + t.Name,   // [materials] storage
        });
        t.Replace(this, tex);
        if (FormatInfo.IsDepth(fmt))
            _freshDepth.Add(tex);   // [wave 2] reads as 1.0 until first rendered into (GL drivers' behaviour)
        t.Format = fmt;
        t.GlFormat = ifmt;
        t.Width = w;
        t.Height = h;
        t.Layers = layers;
        t.HasMips = mips > 1;
    }

    /// <summary>Grow a texture's mip chain to <paramref name="levels"/> (copies the existing levels).</summary>
    private void GrowMips(GlTex t, int levels)
    {
        var old = t.Gpu!;
        if (old.MipLevels >= levels && (!t.Storage || (old.Usage & TextureUsage.Storage) != 0))
            return;   // [malleus-perf2] (or gains the storage usage)
        BreakPass();
        var tex = Device.CreateTexture(new TextureDesc
        {
            Width = t.Width,
            Height = t.Height,
            DepthOrLayers = old.DepthOrLayers,
            MipLevels = levels,
            Format = t.Format,
            Dimension = old.Dimension,
            SampleCount = 1,
            Usage = UsageFor(t.Format) | (t.Storage ? TextureUsage.Storage : 0),
            Label = "gltex" + t.Name,   // [materials] storage
        });
        var enc = EncoderForPass();
        for (int m = 0; m < old.MipLevels; m++)
            for (int l = 0; l < old.DepthOrLayers; l++)
                enc.CopyTextureToTexture(old, tex, Math.Max(1, t.Width >> m), Math.Max(1, t.Height >> m), m, m, l, l);
        t.Replace(this, tex);
        t.HasMips = true;
        t.UsedSerial = Serial;
    }

    /// <summary>End the open pass and run pending clears (before copies / blits recorded outside a pass).</summary>
    private void BreakPass()
    {
        ResolvePendingClears();
        EndPass();
    }

    public unsafe void TexImage2D(TextureTarget target, int level, InternalFormat ifmt, uint width, uint height, int border, PixelFormat format, PixelType type, void* pixels)
    {
        var t = BoundTex(target);
        if (t == null)
            return;
        int w = (int)Math.Max(1u, width), h = (int)Math.Max(1u, height);
        int layer = IsCubeFace(target) ? target - TextureTarget.TextureCubeMapPositiveX : 0;
        if (IsCubeFace(target))
            t.Target = TextureTarget.TextureCubeMap;
        if (level == 0)
        {
            if (t.Gpu != null && pixels != null && t.UsedSerial == Serial && _enc != null)
            {
                HazardFlushes++;
                Flush();
            }
            Allocate(t, IsCubeFace(target) ? TextureTarget.TextureCubeMap : TextureTarget.Texture2D,
                     ifmt, w, h, 1, t.Gpu != null && t.Width == w && t.Height == h ? t.Gpu.MipLevels : 1);
        }
        else
        {
            if (t.Gpu == null)
            {
                WarnOnce("lvl-before-0", "TexImage2D of a mip level before level 0: ignored");
                return;
            }
            if (t.Gpu.MipLevels <= level)
                GrowMips(t, Math.Max(level + 1, FullMips(t.Width, t.Height)));
        }
        if (pixels != null)
            Upload(t, level, layer, 0, 0, w, h, format, type, pixels);
        if (GpuDupes.On && level == 0)
            DupesTex(t, layer, 0, 0, w, h, 1, format, type, pixels);   // [malleus-perf3] diagnostics
    }

    public unsafe void TexImage3D(TextureTarget target, int level, InternalFormat ifmt, uint width, uint height, uint depth, int border, PixelFormat format, PixelType type, void* pixels)
    {
        var t = BoundTex(target);
        if (t == null)
            return;
        int w = (int)Math.Max(1u, width), h = (int)Math.Max(1u, height), d = (int)Math.Max(1u, depth);
        t.Target = target;
        if (level == 0)
            Allocate(t, target, ifmt, w, h, d, t.Gpu != null && t.Width == w && t.Height == h && t.Layers == d ? t.Gpu.MipLevels : 1);
        else if (t.Gpu == null)
            return;
        else if (t.Gpu.MipLevels <= level)
            GrowMips(t, Math.Max(level + 1, FullMips(t.Width, t.Height)));
        if (pixels == null)
            return;
        int lw = Math.Max(1, w), lh = Math.Max(1, h);
        UploadLayers(t, level, 0, d, 0, 0, lw, lh, format, type, pixels);   // [wyrdmark-assets] one staged write per chunk of layers
        if (GpuDupes.On && level == 0)
            DupesTex(t, 0, 0, 0, lw, lh, d, format, type, pixels);   // [malleus-perf3] diagnostics
    }

    public unsafe void TexSubImage2D(TextureTarget target, int level, int x, int y, uint width, uint height, PixelFormat format, PixelType type, void* pixels)
    {
        var t = BoundTex(target);
        if (t?.Gpu == null || pixels == null)
            return;
        if (t.UsedSerial == Serial && _enc != null)
        {
            HazardFlushes++;
            Flush();
        }
        int layer = IsCubeFace(target) ? target - TextureTarget.TextureCubeMapPositiveX : 0;
        Upload(t, level, layer, x, y, (int)width, (int)height, format, type, pixels);
        if (GpuDupes.On && level == 0)
            DupesTex(t, layer, x, y, (int)width, (int)height, 1, format, type, pixels);   // [malleus-perf3] diagnostics
    }

    /// <summary>[malleus-perf3] <see cref="GpuDupes"/>: a whole level-0 upload of a plain 2D texture / array is hashed; a
    /// partial one (or a cube face) drops the texture from the tally.</summary>
    private unsafe void DupesTex(GlTex t, int layer, int x, int y, int w, int h, int layers, PixelFormat format, PixelType type, void* pixels)
    {
        bool whole = pixels != null && layer == 0 && x == 0 && y == 0 && w == t.Width && h == t.Height && layers == t.Layers && t.Target != TextureTarget.TextureCubeMap;
        if (!whole)
        {
            GpuDupes.Forget(true, t.Name);
            return;
        }
        long total = (long)SourceRowBytes(w, format, type) * h * layers;
        if (total <= 0 || total > int.MaxValue)
        {
            GpuDupes.Forget(true, t.Name);
            return;
        }
        // the last row of the last layer may be unpadded: hash up to the exact end GL reads
        long exact = total - SourceRowBytes(w, format, type) + (long)w * Components(format) * ComponentSize(type);
        GpuDupes.Texture(t.Name, w, h, layers, t.Format, new ReadOnlySpan<byte>(pixels, (int)exact));
    }

    public unsafe void TexSubImage3D(TextureTarget target, int level, int x, int y, int z, uint width, uint height, uint depth, PixelFormat format, PixelType type, void* pixels)
    {
        var t = BoundTex(target);
        if (t?.Gpu == null || pixels == null)
            return;
        if (t.UsedSerial == Serial && _enc != null)
        {
            HazardFlushes++;
            Flush();
        }
        UploadLayers(t, level, z, (int)depth, x, y, (int)width, (int)height, format, type, pixels);   // [wyrdmark-assets]
    }

    // ── [wyrdmark-assets] bounded texture staging ─────────────────────────────────────────────────────────────────────
    // wgpu stages every queue.writeTexture in its own buffer until the submission that follows it has finished on the GPU.
    // Big arrays / volumes / textures are written in chunks of ≤ TextureChunkBytes (one call per chunk of whole layers, or of
    // row bands of one image), and once TextureStageBudget bytes were staged since the last wait, everything recorded so far
    // is submitted and waited for: a load of any size stays within ~budget of staging memory. BDV_TEX_STAGE_MB (default 48).
    private static readonly long TextureStageBudget = (long.TryParse(Environment.GetEnvironmentVariable("BDV_TEX_STAGE_MB"), out var tsm) && tsm > 0 ? tsm : 48) << 20;
    private const long TextureChunkBytes = 8L << 20;
    private long _texStaged;
    /// <summary>[wyrdmark-assets] Texture bytes handed to queue writes / chunked writes / staging waits (counters).</summary>
    public long TextureStagedBytes
    {
        get; private set;
    }
    public long TextureStageChunks
    {
        get; private set;
    }
    public long TextureStageWaits
    {
        get; private set;
    }

    private void StageTexture(long bytes)
    {
        if (_texStaged > 0 && _texStaged + bytes > TextureStageBudget)
        {
            // land what is staged: submit everything recorded (GL order: uploads before the commands after them) and wait
            if (_pass == null)
            {
                Flush();
                WaitPending();
                Device.WaitLastSubmission();
                TextureStageWaits++;
                _texStaged = 0;
            }
        }
        _texStaged += bytes;
        TextureStagedBytes += bytes;
        TextureStageChunks++;
    }
    /// <summary>The frame ended: its staging is bounded by the frames-in-flight wait from here on.</summary>
    private void TextureStageFrameEnd() => _texStaged = 0;

    /// <summary>[wyrdmark-assets] <paramref name="layers"/> layers of one region (consecutive images of SourceRowBytes × h): same
    /// format → one write per chunk of whole layers; otherwise layer by layer through <see cref="Upload"/>.</summary>
    private unsafe void UploadLayers(GlTex t, int level, int layer0, int layers, int x, int y, int w, int h, PixelFormat format, PixelType type, void* pixels)
    {
        int srcRow = SourceRowBytes(w, format, type);
        long image = (long)srcRow * h;
        bool same = !FormatInfo.IsDepth(t.Format) && Components(format) == DstChannels(t.Format) && SameComponent(t.Format, type) && format != PixelFormat.Bgra && format != PixelFormat.Bgr;
        if (layers <= 1 || !same)
        {
            for (int l = 0; l < layers; l++)
                Upload(t, level, layer0 + l, x, y, w, h, format, type, (byte*)pixels + image * l);
            return;
        }
        WaitPendingFor(t.UsedSerial);
        int per = (int)Math.Clamp(TextureChunkBytes / Math.Max(1, image), 1, layers);
        long tight = (long)w * Components(format) * ComponentSize(type);
        for (int l = 0; l < layers; l += per)
        {
            int n = Math.Min(per, layers - l);
            long len = image * (n - 1) + (long)srcRow * (h - 1) + tight;   // the last row of the last layer may be unpadded
            if (len > int.MaxValue)
            {
                for (int k = 0; k < n; k++)
                    Upload(t, level, layer0 + l + k, x, y, w, h, format, type, (byte*)pixels + image * (l + k));
                continue;
            }
            StageTexture(len);
            Device.WriteTextureLayers(t.Gpu!, new ReadOnlySpan<byte>((byte*)pixels + image * l, (int)len), srcRow, x, y, w, h, level, layer0 + l, n);
        }
    }

    private static int Components(PixelFormat f) => f switch
    {
        PixelFormat.Red or PixelFormat.RedInteger or PixelFormat.DepthComponent or PixelFormat.Alpha => 1,
        PixelFormat.RG or PixelFormat.RGInteger => 2,
        PixelFormat.Rgb or PixelFormat.Bgr or PixelFormat.RgbInteger => 3,
        _ => 4,
    };

    private static int ComponentSize(PixelType t) => t switch
    {
        PixelType.UnsignedByte or PixelType.Byte => 1,
        PixelType.HalfFloat or PixelType.UnsignedShort or PixelType.Short => 2,
        _ => 4,
    };

    private int SourceRowBytes(int w, PixelFormat f, PixelType t)
    {
        int row = (_unpackRowLength > 0 ? _unpackRowLength : w) * Components(f) * ComponentSize(t);
        return (row + _unpackAlignment - 1) / _unpackAlignment * _unpackAlignment;
    }

    /// <summary>Upload a region: GL's client format/type converted to the texture's storage format when they differ.</summary>
    private unsafe void Upload(GlTex t, int level, int layer, int x, int y, int w, int h, PixelFormat format, PixelType type, void* pixels)
    {
        WaitPendingFor(t.UsedSerial);   // [wave 3 perf] never under an encoder in flight that reads it (RhiGl.Async.cs)
        if (FormatInfo.IsDepth(t.Format))
        {
            WarnOnce("depth-upload", "uploading texels into a depth texture is not supported on WebGPU: ignored");
            return;
        }
        int srcC = Components(format), srcS = ComponentSize(type);
        int srcRow = SourceRowBytes(w, format, type);
        int dstBpp = FormatInfo.BytesPerPixel(t.Format);
        int dstC = DstChannels(t.Format);
        bool same = srcC == dstC && SameComponent(t.Format, type) && format != PixelFormat.Bgra && format != PixelFormat.Bgr;
        long total = (long)srcRow * (h - 1) + (long)w * srcC * srcS;
        if (same)
        {
            // [wyrdmark-assets] big images go in row bands within the staging budget
            if (total <= TextureChunkBytes)
            {
                StageTexture(total);
                Device.WriteTexture(t.Gpu!, new ReadOnlySpan<byte>(pixels, (int)total), srcRow, x, y, w, h, level, layer);
                return;
            }
            int band = (int)Math.Max(1, TextureChunkBytes / srcRow);
            for (int r = 0; r < h; r += band)
            {
                int n = Math.Min(band, h - r);
                long len = (long)srcRow * (n - 1) + (long)w * srcC * srcS;
                StageTexture(len);
                Device.WriteTexture(t.Gpu!, new ReadOnlySpan<byte>((byte*)pixels + (long)srcRow * r, (int)len), srcRow, x, y + r, w, n, level, layer);
            }
            return;
        }
        var dst = new byte[w * h * dstBpp];
        var sp = (byte*)pixels;
        Span<float> c = stackalloc float[4];
        bool bgr = format is PixelFormat.Bgra or PixelFormat.Bgr;
        for (int row = 0; row < h; row++)
        {
            byte* s = sp + (long)row * srcRow;
            for (int col = 0; col < w; col++)
            {
                c[0] = 0;
                c[1] = 0;
                c[2] = 0;
                c[3] = 1;
                for (int k = 0; k < srcC; k++)
                    c[k] = ReadComponent(s + (col * srcC + k) * srcS, type);
                if (bgr)
                    (c[0], c[2]) = (c[2], c[0]);
                if (format == PixelFormat.Alpha)
                {
                    c[3] = c[0];
                    c[0] = 0;
                }
                WriteTexel(dst.AsSpan((row * w + col) * dstBpp, dstBpp), t.Format, c);
            }
        }
        StageTexture(dst.Length);   // [wyrdmark-assets]
        Device.WriteTexture(t.Gpu!, dst, w * dstBpp, x, y, w, h, level, layer);
    }

    private static int DstChannels(GpuFormat f) => f switch
    {
        GpuFormat.R8Unorm or GpuFormat.R16Float or GpuFormat.R32Float or GpuFormat.R32Uint or GpuFormat.R32Sint => 1,
        GpuFormat.RG8Unorm or GpuFormat.RG16Float or GpuFormat.RG32Float => 2,
        _ => 4,
    };

    private static bool SameComponent(GpuFormat f, PixelType t) => f switch
    {
        GpuFormat.R8Unorm or GpuFormat.RG8Unorm or GpuFormat.Rgba8Unorm or GpuFormat.Rgba8UnormSrgb => t == PixelType.UnsignedByte,
        GpuFormat.R16Float or GpuFormat.RG16Float or GpuFormat.Rgba16Float => t == PixelType.HalfFloat,
        GpuFormat.R32Float or GpuFormat.RG32Float or GpuFormat.Rgba32Float => t == PixelType.Float,
        GpuFormat.R32Uint or GpuFormat.Rgba32Uint => t == PixelType.UnsignedInt,
        GpuFormat.R32Sint => t == PixelType.Int,
        _ => false,
    };

    private static unsafe float ReadComponent(byte* p, PixelType t) => t switch
    {
        PixelType.UnsignedByte => *p / 255f,
        PixelType.Byte => Math.Max(-1f, *(sbyte*)p / 127f),
        PixelType.HalfFloat => (float)*(Half*)p,
        PixelType.UnsignedShort => *(ushort*)p / 65535f,
        PixelType.Short => Math.Max(-1f, *(short*)p / 32767f),
        PixelType.UnsignedInt => *(uint*)p,
        PixelType.Int => *(int*)p,
        _ => *(float*)p,
    };

    private static void WriteTexel(Span<byte> d, GpuFormat f, ReadOnlySpan<float> c)
    {
        switch (f)
        {
            case GpuFormat.R8Unorm:
                d[0] = U8(c[0]);
                break;
            case GpuFormat.RG8Unorm:
                d[0] = U8(c[0]);
                d[1] = U8(c[1]);
                break;
            case GpuFormat.Rgba8Unorm or GpuFormat.Rgba8UnormSrgb:
                for (int i = 0; i < 4; i++)
                    d[i] = U8(c[i]);
                break;
            case GpuFormat.R16Float:
                MemoryMarshal.Write(d, (Half)c[0]);
                break;
            case GpuFormat.RG16Float:
                for (int i = 0; i < 2; i++)
                    MemoryMarshal.Write(d[(i * 2)..], (Half)c[i]);
                break;
            case GpuFormat.Rgba16Float:
                for (int i = 0; i < 4; i++)
                    MemoryMarshal.Write(d[(i * 2)..], (Half)c[i]);
                break;
            case GpuFormat.R32Float:
                MemoryMarshal.Write(d, c[0]);
                break;
            case GpuFormat.RG32Float:
                for (int i = 0; i < 2; i++)
                    MemoryMarshal.Write(d[(i * 4)..], c[i]);
                break;
            case GpuFormat.Rgba32Float:
                for (int i = 0; i < 4; i++)
                    MemoryMarshal.Write(d[(i * 4)..], c[i]);
                break;
            case GpuFormat.R32Uint:
                MemoryMarshal.Write(d, (uint)c[0]);
                break;
            case GpuFormat.R32Sint:
                MemoryMarshal.Write(d, (int)c[0]);
                break;
            case GpuFormat.Rgba32Uint:
                for (int i = 0; i < 4; i++)
                    MemoryMarshal.Write(d[(i * 4)..], (uint)c[i]);
                break;
            default:
                for (int i = 0; i < Math.Min(4, d.Length); i++)
                    d[i] = U8(c[i]);
                break;
        }
        static byte U8(float v) => (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);
    }

    public void TexBuffer(TextureTarget target, uint buffer)
    {
        var t = BoundTex(target);
        if (t == null)
            return;
        t.Target = TextureTarget.TextureBuffer;
        t.TexBuffer = Buf(buffer);
    }

    // ── mipmaps ─────────────────────────────────────────────────────────────────────────────────────────────────────

    private readonly RhiMipmaps _mips;
    /// <summary>[malleus-perf2] <c>BDV_ARRAY_MIPS=render</c>: 2D arrays get their mips from a render pass per layer and level, as before
    /// the compute path (an A/B switch).</summary>
    private static readonly bool ArrayMipsByRender = Environment.GetEnvironmentVariable("BDV_ARRAY_MIPS") == "render";
    /// <summary>[malleus-perf2] The compute pass runs on a scratch storage array and the levels are copied back, so the texture itself
    /// never gets the storage usage: on Apple GPUs a shader-writable texture is not losslessly compressed, and sampling MALLEUS's
    /// impostor arrays with that usage cost 1.4 ms of GPU a frame in the forest (p10 18.9 → 20.3 ms; the copies: 19.7 against the
    /// render path's 20.0). <c>BDV_ARRAY_MIPS=storage</c>: compute straight into the texture (it gets the storage usage).</summary>
    private static readonly bool ArrayMipsByCopy = Environment.GetEnvironmentVariable("BDV_ARRAY_MIPS") != "storage";

    public void GenerateMipmap(TextureTarget target)
    {
        var t = BoundTex(target);
        if (t?.Gpu == null)
            return;
        if (FormatInfo.IsDepth(t.Format) || t.Format is GpuFormat.R32Uint or GpuFormat.R32Sint or GpuFormat.Rgba32Uint)
            return;
        int want = FullMips(t.Width, t.Height);
        if (t.MaxLevel < want - 1)
            want = Math.Max(1, t.MaxLevel + 1);
        if (want <= 1)
            return;
        // [malleus-perf2] a 2D array of a storage-capable format gets its mips in compute (RhiMipmaps.GenerateArray): give it the
        // storage usage (re-created with its levels copied, once — as a mip chain that grows is)
        // [wyrdmark-assets] sRGB arrays too (WYRDMARK's 982-layer swatch array: 5 892 render passes + their views took the footprint
        // from 0.1 to 4.9 GB): never storage-capable themselves, they always go through the scratch (rgba8unorm, filtered in linear)
        bool srgbArray = t.Format == GpuFormat.Rgba8UnormSrgb;
        bool arrayCompute = !ArrayMipsByRender && t.Gpu.Dimension == TextureDimension.D2Array && t.Gpu.DepthOrLayers > 1 && t.Format is GpuFormat.Rgba8Unorm or GpuFormat.Rgba16Float or GpuFormat.Rgba8UnormSrgb && Device.Caps.Compute;
        if (arrayCompute && !t.Storage && !ArrayMipsByCopy && !srgbArray)
            t.Storage = true;
        if (t.Gpu.MipLevels < want || (t.Storage && (t.Gpu.Usage & TextureUsage.Storage) == 0))
            GrowMips(t, Math.Max(want, t.Gpu.MipLevels));
        BreakPass();
        if (arrayCompute && (ArrayMipsByCopy || srgbArray) && (t.Gpu.Usage & TextureUsage.Storage) == 0)
            _mips.GenerateArrayViaScratch(t.Gpu, Math.Min(want, t.Gpu.MipLevels));
        else
            _mips.Generate(t.Gpu, Math.Min(want, t.Gpu.MipLevels));
        t.HasMips = true;
        t.UsedSerial = Serial;
        t.Sampler = null;
    }

    // ── sampler state ───────────────────────────────────────────────────────────────────────────────────────────────

    public void TexParameter(TextureTarget target, TextureParameterName p, int v)
    {
        var t = BoundTex(target);
        if (t == null)
            return;
        switch (p)
        {
            case TextureParameterName.TextureWrapS:
                t.WrapS = (TextureWrapMode)v;
                break;
            case TextureParameterName.TextureWrapT:
                t.WrapT = (TextureWrapMode)v;
                break;
            case TextureParameterName.TextureWrapR:
                t.WrapR = (TextureWrapMode)v;
                break;
            case TextureParameterName.TextureMinFilter:
                t.MinFilter = (TextureMinFilter)v;
                break;
            case TextureParameterName.TextureMagFilter:
                t.MagFilter = (TextureMagFilter)v;
                break;
            case TextureParameterName.TextureBaseLevel:
                t.BaseLevel = v;
                break;
            case TextureParameterName.TextureMaxLevel:
                t.MaxLevel = v;
                break;
            case TextureParameterName.TextureMinLod:
                t.MinLod = v;
                break;
            case TextureParameterName.TextureMaxLod:
                t.MaxLod = v;
                break;
            case TextureParameterName.TextureCompareMode:
                t.CompareRef = v != 0;
                break;
            case TextureParameterName.TextureCompareFunc:
                t.CompareFunc = (DepthFunction)v;
                break;
            default:
                return;
        }
        t.Sampler = null;
    }

    public void TexParameter(TextureTarget target, TextureParameterName p, float v)
    {
        var t = BoundTex(target);
        if (t == null)
            return;
        switch (p)
        {
            case TextureParameterName.TextureMinLod:
                t.MinLod = v;
                break;
            case TextureParameterName.TextureMaxLod:
                t.MaxLod = v;
                break;
            case TextureParameterName.TextureLodBias:
                t.LodBias = v;
                if (v != 0)
                    WarnOnce("lodbias", "GL_TEXTURE_LOD_BIAS has no WebGPU sampler equivalent: ignored");
                break;
            default:
                TexParameter(target, p, (int)v);
                return;
        }
        t.Sampler = null;
    }

    /// <summary>GLEnum parameters (GL_TEXTURE_MAX_ANISOTROPY).</summary>
    public void TexParameter(TextureTarget target, GLEnum p, float v)
    {
        var t = BoundTex(target);
        if (t == null)
            return;
        if ((int)p == 0x84FE)
        {
            t.Anisotropy = v;
            t.Sampler = null;
        }
        else
            TexParameter(target, (TextureParameterName)(int)p, v);
    }

    public unsafe void TexParameter(TextureTarget target, TextureParameterName p, float* v)
    {
        if (p == TextureParameterName.TextureBorderColor)
            return;   // no border colours on WebGPU (ShadowMap keeps a lit border instead)
        if (v != null)
            TexParameter(target, p, *v);
    }

    private readonly record struct SamplerKey(FilterMode Min, FilterMode Mag, FilterMode Mip, AddressMode U, AddressMode V, AddressMode W, float LodMin, float LodMax, int Aniso, CompareFunction? Cmp);
    private readonly Dictionary<SamplerKey, GpuSampler> _samplers = new();

    private GpuSampler SamplerFor(GlTex t)
    {
        if (t.Sampler != null)
            return t.Sampler;
        static AddressMode A(TextureWrapMode w) => w switch
        {
            TextureWrapMode.ClampToEdge or TextureWrapMode.ClampToBorder => AddressMode.ClampToEdge,
            TextureWrapMode.MirroredRepeat => AddressMode.MirrorRepeat,
            _ => AddressMode.Repeat,
        };
        var (min, mip, mipmapped) = t.MinFilter switch
        {
            TextureMinFilter.Nearest => (FilterMode.Nearest, FilterMode.Nearest, false),
            TextureMinFilter.Linear => (FilterMode.Linear, FilterMode.Nearest, false),
            TextureMinFilter.NearestMipmapNearest => (FilterMode.Nearest, FilterMode.Nearest, true),
            TextureMinFilter.LinearMipmapNearest => (FilterMode.Linear, FilterMode.Nearest, true),
            TextureMinFilter.NearestMipmapLinear => (FilterMode.Nearest, FilterMode.Linear, true),
            _ => (FilterMode.Linear, FilterMode.Linear, true),
        };
        var mag = t.MagFilter == TextureMagFilter.Nearest ? FilterMode.Nearest : FilterMode.Linear;
        // float32 / integer / depth textures are not filterable without device features: GL would filter (or sample
        // nearest for integers); keep validation happy with nearest.
        bool unfilterable = t.Format is GpuFormat.R32Uint or GpuFormat.R32Sint or GpuFormat.Rgba32Uint || FormatInfo.IsDepth(t.Format);
        if (unfilterable)
        {
            min = mag = mip = FilterMode.Nearest;
        }
        int levels = t.Gpu?.MipLevels ?? 1;
        float lodMin = Math.Clamp(t.MinLod, 0, 32), lodMax;
        if (!mipmapped || levels <= 1)
        {
            lodMax = 0.25f;
            mip = FilterMode.Nearest;
            lodMin = 0;
        }   // GL: non-mipmap min filters sample the base level only
        else
            lodMax = Math.Clamp(Math.Min(t.MaxLod, Math.Min(t.MaxLevel, levels - 1)), lodMin, 32);
        int aniso = min == FilterMode.Linear && mag == FilterMode.Linear && mip == FilterMode.Linear ? Math.Clamp((int)t.Anisotropy, 1, 16) : 1;
        var key = new SamplerKey(min, mag, mip, A(t.WrapS), A(t.WrapT), A(t.WrapR), lodMin, lodMax, aniso, t.CompareRef ? Compare(t.CompareFunc) : null);
        if (!_samplers.TryGetValue(key, out var s))
        {
            s = Device.CreateSampler(new SamplerDesc
            {
                MinFilter = min,
                MagFilter = mag,
                MipFilter = mip,
                AddressU = key.U,
                AddressV = key.V,
                AddressW = key.W,
                LodMin = lodMin,
                LodMax = lodMax,
                MaxAnisotropy = aniso,
                Compare = key.Cmp,
            });
            _samplers[key] = s;
        }
        return t.Sampler = s;
    }

    // ── renderbuffers ───────────────────────────────────────────────────────────────────────────────────────────────

    internal sealed class GlRb
    {
        public readonly uint Name;
        public GpuTexture? Gpu;
        public int Version;
        public GlRb(uint n)
        {
            Name = n;
        }
        public void Free()
        {
            Gpu?.Dispose();
            Gpu = null;
        }
    }

    private readonly Dictionary<uint, GlRb?> _renderbuffers = new();
    private uint _nextRb = 1;
    private GlRb? _rb;

    public uint GenRenderbuffer()
    {
        uint n = _nextRb++;
        _renderbuffers[n] = new GlRb(n);
        return n;
    }
    public void DeleteRenderbuffer(uint name)
    {
        if (!_renderbuffers.TryGetValue(name, out var r) || r == null)
            return;
        _renderbuffers.Remove(name);
        Bury(r.Gpu);
        r.Gpu = null;
        r.Version++;
    }
    public void BindRenderbuffer(uint name) => _rb = name == 0 ? null : _renderbuffers.TryGetValue(name, out var r) ? r : (_renderbuffers[name] = new GlRb(name));
    public void RenderbufferStorage(InternalFormat ifmt, uint w, uint h) => RenderbufferStorageMultisample(0, ifmt, w, h);

    /// <summary>glRenderbufferStorage(Multisample). [wave 3] <paramref name="samples"/> &gt; 1 → a 4× multisampled render target
    /// (WebGPU offers 1 and 4; other counts are rounded to 4, reported once), resolved by <see cref="BlitFramebuffer"/>.</summary>
    public void RenderbufferStorageMultisample(int samples, InternalFormat ifmt, uint w, uint h)
    {
        if (_rb == null)
            return;
        var fmt = MapFormat(ifmt, out _);
        if (fmt == GpuFormat.Depth32Float && ifmt is InternalFormat.DepthComponent24 or InternalFormat.DepthComponent16 or InternalFormat.DepthComponent)
            fmt = GpuFormat.Depth24Plus;
        if (fmt == GpuFormat.Undefined)
            fmt = GpuFormat.Rgba8Unorm;
        int sc = samples <= 1 ? 1 : Array.IndexOf(Device.Caps.MultisampleCounts, samples) >= 0 ? samples : 4;
        if (samples > 1 && samples != sc)
            WarnOnce("msaa-count", $"{samples}x multisampling is not available on this adapter: 4x instead");
        Bury(_rb.Gpu);
        var desc = TextureDesc.D2((int)Math.Max(1, w), (int)Math.Max(1, h), fmt,
            FormatInfo.IsDepth(fmt) ? TextureUsage.RenderTarget | TextureUsage.Sampled | (sc > 1 ? 0 : TextureUsage.CopySrc)   // (depth blits read it: RhiGl.DepthBlit.cs)
            : sc > 1 ? TextureUsage.RenderTarget : TextureUsage.RenderTarget | TextureUsage.CopySrc | TextureUsage.Sampled, label: "glrb" + _rb.Name);
        desc.SampleCount = sc;
        _rb.Gpu = Device.CreateTexture(desc);
        if (FormatInfo.IsDepth(fmt))
            _freshDepth.Add(_rb.Gpu);   // [wave 2] see _freshDepth
        _rb.Version++;
    }

    // ── framebuffers ────────────────────────────────────────────────────────────────────────────────────────────────

    internal struct Att
    {
        public GlTex? Tex; public GlRb? Rb; public int Level, Layer;
    }

    internal sealed class GlFbo
    {
        public readonly uint Name;
        public readonly Att[] Color = new Att[8];
        public Att Depth;
        public bool NoDraw;
        public int DrawCount = 1;
        /// <summary>[mrt] glReadBuffer: the colour attachment ReadPixels / BlitFramebuffer read.</summary>
        public int ReadIndex;
        public int Version = 1;
        public Target? Cached;
        public int CachedStamp;
        public GlFbo(uint n)
        {
            Name = n;
        }
    }

    /// <summary>A resolved render target: attachment views, formats and size.</summary>
    internal sealed class Target
    {
        public GpuTextureView?[] Color = Array.Empty<GpuTextureView?>();
        public GpuFormat[] ColorFormats = Array.Empty<GpuFormat>();
        public int ColorCount;
        public GpuTextureView? Depth;
        public GpuFormat DepthFormat;
        public int Width, Height;
        public int FormatKey;
        public GlTex?[] Textures = Array.Empty<GlTex?>();
        /// <summary>[wave 3] Samples of the attachments (1, or 4 for multisampled renderbuffers).</summary>
        public int SampleCount = 1;
    }

    private readonly Dictionary<uint, GlFbo?> _fbos = new();
    private uint _nextFbo = 1;
    private uint _drawFbo, _readFbo;
    private GpuTexture? _defaultColor, _defaultDepth;
    private GpuTextureView? _defaultColorView, _defaultDepthView;
    private Target? _defaultTarget;
    private int _defaultTargetVersion = -1;

    public uint GenFramebuffer()
    {
        uint n = _nextFbo++;
        _fbos[n] = new GlFbo(n);
        return n;
    }
    public void DeleteFramebuffer(uint name)
    {
        if (name == 0 || !_fbos.ContainsKey(name))
            return;
        if (_drawFbo == name)
        {
            BreakPass();
            _drawFbo = 0;
        }
        if (_pass != null && _passFbo == name)
            EndPass();   // [dom-gpu] a pass kept open on it (RhiGl.PassMerge.cs)
        if (_readFbo == name)
            _readFbo = 0;
        _fbos.Remove(name);
    }

    public uint DrawFramebuffer => _drawFbo;
    public uint ReadFramebuffer => _readFbo;

    public void BindFramebuffer(FramebufferTarget target, uint name)
    {
        if (name != 0 && !_fbos.ContainsKey(name))
            _fbos[name] = new GlFbo(name);
        if (target is FramebufferTarget.Framebuffer or FramebufferTarget.DrawFramebuffer)
        {
            if (_drawFbo != name)
            {
                if (!SwitchFramebufferLazily(name))
                    BreakPass();   // [dom-gpu] RhiGl.PassMerge.cs
                _drawFbo = name;
                if (_pass != null && _passFbo == name)
                    ResumePass();
            }
        }
        if (target is FramebufferTarget.Framebuffer or FramebufferTarget.ReadFramebuffer)
            _readFbo = name;
    }

    private GlFbo? FboFor(FramebufferTarget target)
    {
        uint n = target == FramebufferTarget.ReadFramebuffer ? _readFbo : _drawFbo;
        return n != 0 && _fbos.TryGetValue(n, out var f) ? f : null;
    }

    private void Attach(FramebufferTarget target, FramebufferAttachment att, Att a)
    {
        var f = FboFor(target);
        if (f == null)
        {
            WarnOnce("attach-default", "attaching to the default framebuffer: ignored");
            return;
        }
        if (target != FramebufferTarget.ReadFramebuffer && _drawFbo == f.Name)
            BreakPass();
        if (att is FramebufferAttachment.DepthAttachment or FramebufferAttachment.DepthStencilAttachment)
            f.Depth = a;
        else if (att >= FramebufferAttachment.ColorAttachment0 && att <= FramebufferAttachment.ColorAttachment7)
            f.Color[att - FramebufferAttachment.ColorAttachment0] = a;
        f.Version++;
    }

    public void FramebufferTexture2D(FramebufferTarget target, FramebufferAttachment att, TextureTarget texTarget, uint texture, int level)
        => Attach(target, att, new Att { Tex = Tex(texture), Level = level, Layer = IsCubeFace(texTarget) ? texTarget - TextureTarget.TextureCubeMapPositiveX : 0 });
    public void FramebufferTextureLayer(FramebufferTarget target, FramebufferAttachment att, uint texture, int level, int layer)
        => Attach(target, att, new Att { Tex = Tex(texture), Level = level, Layer = layer });
    public void FramebufferRenderbuffer(FramebufferTarget target, FramebufferAttachment att, uint rb)
        => Attach(target, att, new Att { Rb = rb != 0 && _renderbuffers.TryGetValue(rb, out var r) ? r : null });

    public void DrawBuffer(bool none)
    {
        var f = FboFor(FramebufferTarget.DrawFramebuffer);
        if (f == null)
            return;
        if (_drawFbo == f.Name)
            BreakPass();
        f.NoDraw = none;
        f.DrawCount = 1;
        f.Version++;
    }

    public void DrawBuffers(int n)
    {
        var f = FboFor(FramebufferTarget.DrawFramebuffer);
        if (f == null)
            return;
        if (_drawFbo == f.Name)
            BreakPass();
        f.NoDraw = n == 0;
        f.DrawCount = Math.Max(1, n);
        f.Version++;
    }

    /// <summary>[mrt] glReadBuffer(GL_COLOR_ATTACHMENT0 + <paramref name="index"/>) on the bound read framebuffer.</summary>
    public void ReadBuffer(int index)
    {
        var f = FboFor(FramebufferTarget.ReadFramebuffer);
        if (f != null)
            f.ReadIndex = Math.Clamp(index, 0, f.Color.Length - 1);
    }

    /// <summary>[mrt] The colour view reads come from: attachment 0 of the resolved target, or the attachment glReadBuffer
    /// selected on the read framebuffer.</summary>
    private GpuTextureView? ReadColorView(Target t)
    {
        if (_readFbo != 0 && _fbos.TryGetValue(_readFbo, out var f) && f != null && f.ReadIndex != 0)
        {
            var a = f.Color[f.ReadIndex];
            if (a.Tex?.Gpu != null)
                return a.Tex.AttachmentView(a.Level, a.Layer);
            return a.Rb?.Gpu?.View;
        }
        return t.ColorCount > 0 ? t.Color[0] : null;
    }

    public GLEnum CheckFramebufferStatus(FramebufferTarget target)
    {
        var f = FboFor(target);
        if (f == null)
            return GLEnum.FramebufferComplete;
        var t = ResolveTarget(f.Name);
        return t.ColorCount > 0 || t.Depth != null ? GLEnum.FramebufferComplete : GLEnum.FramebufferIncompleteMissingAttachment;
    }

    private Target DrawTarget() => ResolveTarget(_drawFbo);

    private Target ResolveTarget(uint name)
    {
        if (name == 0)
        {
            if (_defaultTarget != null && _defaultTargetVersion == _targetVersion)
                return _defaultTarget;
            var d = new Target();
            if (_defaultColorView != null)
            {
                d.Color = new GpuTextureView?[] { _defaultColorView };
                d.ColorFormats = new[] { _defaultColor!.Format };
                d.ColorCount = 1;
                d.Width = _defaultColor.Width;
                d.Height = _defaultColor.Height;
            }
            if (_defaultDepthView != null)
            {
                d.Depth = _defaultDepthView;
                d.DepthFormat = _defaultDepth!.Format;
                if (d.ColorCount == 0)
                {
                    d.Width = _defaultDepth.Width;
                    d.Height = _defaultDepth.Height;
                }
            }
            d.FormatKey = FormatKey(d);
            _defaultTarget = d;
            _defaultTargetVersion = _targetVersion;
            return d;
        }
        if (!_fbos.TryGetValue(name, out var f) || f == null)
            return new Target();
        int stamp = f.Version;
        for (int i = 0; i < f.Color.Length; i++)
            stamp = stamp * 31 + (f.Color[i].Tex?.Version ?? 0) * 7 + (f.Color[i].Rb?.Version ?? 0);
        stamp = stamp * 31 + (f.Depth.Tex?.Version ?? 0) * 7 + (f.Depth.Rb?.Version ?? 0);
        if (f.Cached != null && f.CachedStamp == stamp)
            return f.Cached;
        var t = new Target();
        var views = new List<GpuTextureView?>();
        var fmts = new List<GpuFormat>();
        var texs = new List<GlTex?>();
        if (!f.NoDraw)
            for (int i = 0; i < f.DrawCount && i < f.Color.Length; i++)
            {
                var a = f.Color[i];
                GpuTextureView? v = null;
                GpuTexture? g = null;
                if (a.Tex?.Gpu is { } tg)
                {
                    g = tg;
                    v = a.Tex.AttachmentView(a.Level, a.Layer);
                    texs.Add(a.Tex);
                }
                else if (a.Rb?.Gpu is { } rg)
                {
                    g = rg;
                    v = rg.View;
                }
                if (v == null)
                {
                    if (i == 0)
                        break;
                    continue;
                }
                views.Add(v);
                fmts.Add(g!.Format);
                if (t.Width == 0)
                {
                    t.Width = Math.Max(1, g.Width >> a.Level);
                    t.Height = Math.Max(1, g.Height >> a.Level);
                }
            }
        t.Color = views.ToArray();
        t.ColorFormats = fmts.ToArray();
        t.ColorCount = views.Count;
        if (f.Depth.Tex?.Gpu is { } dt)
        {
            t.Depth = f.Depth.Tex.AttachmentView(f.Depth.Level, f.Depth.Layer);
            t.DepthFormat = dt.Format;
            texs.Add(f.Depth.Tex);
            if (t.Width == 0)
            {
                t.Width = Math.Max(1, dt.Width >> f.Depth.Level);
                t.Height = Math.Max(1, dt.Height >> f.Depth.Level);
            }
        }
        else if (f.Depth.Rb?.Gpu is { } dr)
        {
            t.Depth = dr.View;
            t.DepthFormat = dr.Format;
            if (t.Width == 0)
            {
                t.Width = dr.Width;
                t.Height = dr.Height;
            }
        }
        t.Textures = texs.ToArray();
        t.SampleCount = t.ColorCount > 0 ? t.Color[0]!.Texture.SampleCount : t.Depth?.Texture.SampleCount ?? 1;   // [wave 3]
        t.FormatKey = FormatKey(t);
        f.Cached = t;
        f.CachedStamp = stamp;
        return t;
    }

    private static int FormatKey(Target t)
    {
        int k = (int)t.DepthFormat + 1;
        foreach (var f in t.ColorFormats)
            k = k * 37 + (int)f + 1;
        return (k * 11 + t.ColorCount) * 5 + t.SampleCount;   // [wave 3] sample count
    }

    /// <summary>glBlitFramebuffer (colour): a copy when sizes match and the formats agree, else a filtered shader blit.</summary>
    public void BlitFramebuffer(int sx0, int sy0, int sx1, int sy1, int dx0, int dy0, int dx1, int dy1, ClearBufferMask mask, bool linear)
    {
        var src = ResolveTarget(_readFbo);
        var dst = DrawTarget();
        if ((mask & ClearBufferMask.DepthBufferBit) != 0)
            BlitDepth(src, dst, (sx0, sy0, sx1, sy1), (dx0, dy0, dx1, dy1));   // RhiGl.DepthBlit.cs
        if ((mask & ClearBufferMask.ColorBufferBit) == 0)
            return;
        var srcView = ReadColorView(src);   // [mrt] glReadBuffer's attachment
        if (srcView == null || dst.ColorCount == 0)
            return;
        BreakPass();
        var sv = srcView;
        var dv = dst.Color[0]!;
        if (sv.Texture.SampleCount > 1)
            sv = ResolveMultisampled(sv, dv, (sx0, sy0, sx1, sy1), (dx0, dy0, dx1, dy1), out bool done) ?? sv;   // [wave 3]
        else if (dv.Texture.SampleCount > 1)
        {
            WarnOnce("blit-into-msaa", "blitting into a multisampled renderbuffer is not supported on WebGPU: ignored");
            return;
        }
        if (sv.Texture.SampleCount > 1)
        {
            foreach (var t in dst.Textures)
            if (t != null)
                t.UsedSerial = Serial;
            return;
        }   // (resolved straight into the destination)
        AutoResolveTouched(dv.Texture);   // [wyrdmark-gpuprof]
        if (sx0 == 0 && sy0 == 0 && dx0 == 0 && dy0 == 0 && sx1 == dx1 && sy1 == dy1 && sx1 == sv.Width && sy1 == sv.Height && dv.Width == sv.Width && dv.Height == sv.Height
            && sv.Texture.Format == dv.Texture.Format)
            EncoderForPass().CopyTextureToTexture(sv.Texture, dv.Texture, sv.Width, sv.Height, sv.BaseMip, dv.BaseMip, sv.BaseLayer, dv.BaseLayer);
        else
            _mips.Blit(EncoderForPass(), sv, dv, (sx0, sy0, sx1, sy1), (dx0, dy0, dx1, dy1), linear);
        foreach (var t in dst.Textures)
        if (t != null)
            t.UsedSerial = Serial;
        foreach (var t in src.Textures)
        if (t != null)
            t.UsedSerial = Serial;
    }

    /// <summary>glCopyTexSubImage3D (whole-attachment copies only): the read framebuffer's colour attachment into slice
    /// <paramref name="z"/> of the bound 3D / array texture.</summary>
    public void CopyTexSubImage3D(TextureTarget target, int level, int xoff, int yoff, int z, int x, int y, int w, int h)
    {
        var t = BoundTex(target);
        if (t?.Gpu == null)
            return;
        var src = ResolveTarget(_readFbo);
        var sv = ReadColorView(src);
        if (sv == null)
            return;
        if (xoff != 0 || yoff != 0 || x != 0 || y != 0 || w != sv.Width || h != sv.Height || sv.Texture.Format != t.Gpu.Format || sv.Texture.SampleCount > 1)
        {
            WarnOnce("copy3d-partial", "CopyTexSubImage3D: only whole, same-format, single-sampled attachments are copied on WebGPU");
            return;
        }
        BreakPass();
        EncoderForPass().CopyTextureToTexture(sv.Texture, t.Gpu, w, h, sv.BaseMip, level, sv.BaseLayer, z);
        t.UsedSerial = Serial;
        foreach (var tx in src.Textures)
        if (tx != null)
            tx.UsedSerial = Serial;
    }

    /// <summary>A scissored glClear: a quad over the scissor rectangle writing the clear colour / depth.</summary>
    private void ClearRect(Target t, bool color, bool depth)
    {
        var pass = EnsurePass();
        if (pass == null)
            return;
        _mips.ClearQuad(pass, t, color ? _clearColor : null, depth ? _clearDepth : null, _s.ColorMask);
        _lastPipe = null;
        _bindEpoch++;
        _lastBindProg = null;   // the clear program replaced the bound groups
        ApplyViewport();
        _passDraws++;
    }

    // ── queries ─────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>glGetIntegerv for the parameters engine code asks about. Unknown ones write 0.</summary>
    public void GetInteger(GLEnum p, Span<int> data)
    {
        if (data.Length == 0)
            return;
        switch ((int)p)
        {
            case 0x8CA6:
                data[0] = (int)_drawFbo;
                break;                     // GL_(DRAW_)FRAMEBUFFER_BINDING
            case 0x8CAA:
                data[0] = (int)_readFbo;
                break;                     // GL_READ_FRAMEBUFFER_BINDING
            case 0x0BA2:                                                       // GL_VIEWPORT
                var vp = _viewportSet ? _viewport : (0, 0, DrawTarget().Width, DrawTarget().Height);
                data[0] = vp.Item1;
                if (data.Length > 3)
                {
                    data[1] = vp.Item2;
                    data[2] = vp.Item3;
                    data[3] = vp.Item4;
                }
                break;
            case 0x0C10:                                                       // GL_SCISSOR_BOX
                data[0] = _scissorBox.x;
                if (data.Length > 3)
                {
                    data[1] = _scissorBox.y;
                    data[2] = _scissorBox.w;
                    data[3] = _scissorBox.h;
                }
                break;
            case 0x84E0:
                data[0] = (int)TextureUnit.Texture0 + _activeUnit;
                break;   // GL_ACTIVE_TEXTURE
            case 0x8069:
                data[0] = (int)(_unitTex[_activeUnit]?.Name ?? 0);
                break;    // GL_TEXTURE_BINDING_2D
            case 0x8894:
                data[0] = (int)(_arrayBuffer?.Name ?? 0);
                break;             // GL_ARRAY_BUFFER_BINDING
            case 0x85B5:
                data[0] = (int)_vao.Name;
                break;                              // GL_VERTEX_ARRAY_BINDING
            case 0x8CA7:
                data[0] = (int)(_rb?.Name ?? 0);
                break;                       // GL_RENDERBUFFER_BINDING
            case 0x0D33:
                data[0] = Device.Caps.MaxTextureSize;
                break;                  // GL_MAX_TEXTURE_SIZE
            case 0x8872:
            case 0x8B4D:
                data[0] = 16;
                break;                             // GL_MAX_TEXTURE_IMAGE_UNITS / COMBINED
            case 0x8B8D:
                data[0] = 0;
                break;                                           // GL_CURRENT_PROGRAM
            default:
                data.Clear();
                break;
        }
    }

    public float GetFloat(GLEnum p) => (int)p == 0x84FF ? 16f : 0f;   // GL_MAX_TEXTURE_MAX_ANISOTROPY
}

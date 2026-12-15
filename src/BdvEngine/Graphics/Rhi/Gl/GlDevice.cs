using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine.Rhi.Gl;

/// <summary>[webgpu] The OpenGL 4.1 backend of the RHI — the fallback, and the proof that one renderer runs on both.
/// Encoders RECORD into command lists (on any thread); <see cref="Submit"/> replays them on the GL thread through a
/// state-caching executor. (group, binding) pairs map to uniform-block binding points / texture units per pipeline
/// layout, matched to GLSL names through each layout entry's <c>GlName</c>. Not supported on GL 4.1: compute, storage
/// buffers (a read-only storage binding marked <see cref="BindGroupLayoutEntry.GlTexels"/> is read as a buffer texture),
/// firstInstance in indirect args (direct draws emulate firstInstance by offsetting instance-rate buffers).</summary>
public sealed unsafe class GlDevice : GpuDevice
{
    internal readonly GL Gl;
    private readonly GpuCapabilities _caps = new();
    internal readonly GlExecutor Exec;
    private readonly Queue<nint> _fences = new();

    public override GraphicsBackend Backend => GraphicsBackend.Gl;
    public override GpuCapabilities Caps => _caps;

    public GlDevice(GL gl)
    {
        Gl = gl;
        _caps.Backend = "OpenGL " + gl.GetStringS(StringName.Version);
        _caps.Adapter = gl.GetStringS(StringName.Renderer);
        _caps.Compute = false;
        _caps.IndirectFirstInstance = false;
        _caps.MultiDrawIndirect = false;
        _caps.FirstInstance = false;
        _caps.Float32Filterable = true;
        _caps.ParallelEncoding = false;
        gl.GetInteger(GetPName.UniformBufferOffsetAlignment, out int align);
        _caps.MinUniformBufferOffsetAlignment = Math.Max(align, 256);
        gl.GetInteger(GetPName.MaxUniformBlockSize, out int maxUbo);
        _caps.MaxUniformBufferBindingSize = maxUbo;
        gl.GetInteger(GetPName.MaxTextureSize, out int maxTex);
        _caps.MaxTextureSize = maxTex;
        _caps.MaxBindGroups = 4;
        Exec = new GlExecutor(this);
    }

    public override GpuBuffer CreateBuffer(in BufferDesc desc) => new GlBuffer(this, desc);
    public override GpuTexture CreateTexture(in TextureDesc desc) => new GlTexture(this, desc);
    public override GpuSampler CreateSampler(in SamplerDesc desc) => new GlSampler(this, desc);
    public override GpuShaderModule CreateShaderModule(ShaderModuleDesc desc) => new GlShaderModule(this, desc);
    public override GpuBindGroupLayout CreateBindGroupLayout(BindGroupLayoutDesc desc) => new GlBindGroupLayout(desc);
    public override GpuBindGroup CreateBindGroup(BindGroupDesc desc) => new GlBindGroup(desc);
    public override GpuPipelineLayout CreatePipelineLayout(params GpuBindGroupLayout[] groups) => new GlPipelineLayout(groups);
    public override GpuRenderPipeline CreateRenderPipeline(RenderPipelineDesc desc) => new GlRenderPipeline(this, desc);
    public override GpuComputePipeline CreateComputePipeline(ComputePipelineDesc desc)
        => throw new NotSupportedException("OpenGL 4.1 has no compute shaders (check GpuDevice.Caps.Compute)");
    public override GpuCommandEncoder CreateCommandEncoder(string? label = null) => new GlCommandEncoder(this);
    public override GpuRenderBundleEncoder CreateRenderBundleEncoder(RenderBundleEncoderDesc desc) => new GlRenderBundleEncoder();

    public override void WriteBuffer(GpuBuffer buffer, ulong offset, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0)
            return;
        var b = (GlBuffer)buffer;
        Gl.BindBuffer(BufferTargetARB.CopyWriteBuffer, b.Id);
        fixed (byte* p = data)
            Gl.BufferSubData(BufferTargetARB.CopyWriteBuffer, (nint)offset, (nuint)data.Length, p);
        Gl.BindBuffer(BufferTargetARB.CopyWriteBuffer, 0);
    }

    public override void WriteTexture(GpuTexture texture, ReadOnlySpan<byte> data, int bytesPerRow, int x, int y, int width, int height, int mip = 0, int layer = 0)
    {
        var t = (GlTexture)texture;
        var (_, fmt, type) = GlTexture.Formats(t.Format);
        int bpp = FormatInfo.BytesPerPixel(t.Format);
        Gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        Gl.PixelStore(PixelStoreParameter.UnpackRowLength, bytesPerRow / bpp == width ? 0 : bytesPerRow / bpp);
        Exec.InvalidateTextureUnit(0);
        Gl.ActiveTexture(TextureUnit.Texture0);
        Gl.BindTexture(t.Target, t.Id);
        fixed (byte* p = data)
        {
            if (t.Target == TextureTarget.Texture2D)
                Gl.TexSubImage2D(TextureTarget.Texture2D, mip, x, y, (uint)width, (uint)height, fmt, type, p);
            else if (t.Target == TextureTarget.TextureCubeMap)
                Gl.TexSubImage2D(TextureTarget.TextureCubeMapPositiveX + layer, mip, x, y, (uint)width, (uint)height, fmt, type, p);
            else
                Gl.TexSubImage3D(t.Target, mip, x, y, layer, (uint)width, (uint)height, 1, fmt, type, p);
        }
        Gl.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
    }

    public override void Submit(ReadOnlySpan<GpuCommandBuffer> commands)
    {
        foreach (var c in commands)
            Exec.Run(((GlCommandBuffer)c).List);
    }

    public override byte[] ReadTexture(GpuTexture texture, int mip = 0, int layer = 0)
    {
        var t = (GlTexture)texture;
        int w = Math.Max(1, t.Width >> mip), h = Math.Max(1, t.Height >> mip);
        var (_, fmt, type) = GlTexture.Formats(t.Format);
        var data = new byte[w * h * FormatInfo.BytesPerPixel(t.Format)];
        uint fbo = Gl.GenFramebuffer();
        Gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, fbo);
        var att = FormatInfo.IsDepth(t.Format) ? (t.Format == GpuFormat.Depth24PlusStencil8 ? FramebufferAttachment.DepthStencilAttachment : FramebufferAttachment.DepthAttachment) : FramebufferAttachment.ColorAttachment0;
        if (t.Target == TextureTarget.Texture2D)
            Gl.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, att, TextureTarget.Texture2D, t.Id, mip);
        else
            Gl.FramebufferTextureLayer(FramebufferTarget.ReadFramebuffer, att, t.Id, mip, layer);
        if (att == FramebufferAttachment.ColorAttachment0)
            Gl.ReadBuffer(ReadBufferMode.ColorAttachment0);
        Gl.PixelStore(PixelStoreParameter.PackAlignment, 1);
        fixed (byte* p = data)
            Gl.ReadPixels(0, 0, (uint)w, (uint)h, fmt, type, p);
        Gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, 0);
        Gl.DeleteFramebuffer(fbo);
        Exec.InvalidateFramebuffer();
        return data;
    }

    public override byte[] ReadBuffer(GpuBuffer buffer, ulong offset, ulong size)
    {
        var b = (GlBuffer)buffer;
        var data = new byte[size];
        Gl.BindBuffer(BufferTargetARB.CopyReadBuffer, b.Id);
        fixed (byte* p = data)
            Gl.GetBufferSubData(BufferTargetARB.CopyReadBuffer, (nint)offset, (nuint)size, p);
        Gl.BindBuffer(BufferTargetARB.CopyReadBuffer, 0);
        return data;
    }

    public override void WaitIdle()
    {
        Gl.Finish();
        while (_fences.Count > 0)
            Gl.DeleteSync(_fences.Dequeue());
    }

    public override void EndFrame(int maxInFlight = 2)
    {
        _fences.Enqueue(Gl.FenceSync(SyncCondition.SyncGpuCommandsComplete, SyncBehaviorFlags.None));
        while (_fences.Count > Math.Max(1, maxInFlight))
        {
            var f = _fences.Dequeue();
            Gl.ClientWaitSync(f, SyncObjectMask.Bit, 5_000_000_000UL);
            Gl.DeleteSync(f);
        }
    }

    public override void Dispose() => WaitIdle();

    /// <summary>The raw GL API (for code that mixes in its own GL calls; call <see cref="ResetStateCache"/> after).</summary>
    public GL Api => Gl;
    /// <summary>Forget cached GL state after foreign GL code ran (the engine's renderer, ImGui, raw benchmark loops).</summary>
    public void ResetStateCache() => Exec.InvalidateAll();

    /// <summary>A view standing for the window's default framebuffer (what a GL "surface" renders into).</summary>
    public GpuTextureView DefaultFramebuffer(int width, int height) => new GlTextureView(GlTexture.DefaultFramebuffer(width, height), 0, 0);
}

public sealed unsafe class GlBuffer : GpuBuffer
{
    private readonly GlDevice _d;
    internal uint Id;
    /// <summary>The GL buffer name (for code mixing raw GL calls).</summary>
    public uint GlId => Id;

    internal GlBuffer(GlDevice d, in BufferDesc desc)
    {
        _d = d;
        Size = desc.Size;
        Usage = desc.Usage;
        Label = desc.Label;
        Id = d.Gl.GenBuffer();
        d.Gl.BindBuffer(BufferTargetARB.CopyWriteBuffer, Id);
        var hint = (desc.Usage & (BufferUsage.Uniform | BufferUsage.CopyDst)) != 0 ? BufferUsageARB.DynamicDraw : BufferUsageARB.StaticDraw;
        d.Gl.BufferData(BufferTargetARB.CopyWriteBuffer, (nuint)Math.Max(desc.Size, 4), null, hint);
        d.Gl.BindBuffer(BufferTargetARB.CopyWriteBuffer, 0);
    }

    private uint[]? _texelTex;

    /// <summary>A buffer texture over this whole buffer (GL 4.1: no glTexBufferRange), created on first use per texel
    /// format. GL thread only.</summary>
    internal uint TexelTexture(GlTexelBuffer texels)
    {
        _texelTex ??= new uint[4];
        ref uint id = ref _texelTex[(int)texels];
        if (id != 0)
            return id;
        var gl = _d.Gl;
        id = gl.GenTexture();
        gl.BindTexture(TextureTarget.TextureBuffer, id);
        gl.TexBuffer(TextureTarget.TextureBuffer, texels switch
        {
            GlTexelBuffer.Sint4 => SizedInternalFormat.Rgba32i,
            GlTexelBuffer.Uint4 => SizedInternalFormat.Rgba32ui,
            _ => SizedInternalFormat.Rgba32f,
        }, Id);
        gl.BindTexture(TextureTarget.TextureBuffer, 0);
        return id;
    }

    protected override void Release()
    {
        if (_texelTex != null)
        foreach (var t in _texelTex)
        if (t != 0)
            _d.Gl.DeleteTexture(t);
        _texelTex = null;
        if (Id != 0)
        {
            _d.Gl.DeleteBuffer(Id);
            Id = 0;
        }
    }
}

public sealed unsafe class GlTexture : GpuTexture
{
    private readonly GlDevice? _d;
    internal uint Id;
    internal TextureTarget Target;
    internal bool IsDefaultFramebuffer;
    /// <summary>The GL texture name (for code mixing raw GL calls).</summary>
    public uint GlId => Id;
    private GlTextureView? _view;

    private GlTexture()
    {
    }

    internal static GlTexture DefaultFramebuffer(int w, int h)
        => new()
        {
            Width = w,
            Height = h,
            DepthOrLayers = 1,
            MipLevels = 1,
            Format = GpuFormat.Rgba8Unorm,
            Usage = TextureUsage.RenderTarget,
            IsDefaultFramebuffer = true,
            Target = TextureTarget.Texture2D
        };

    internal GlTexture(GlDevice d, in TextureDesc desc)
    {
        _d = d;
        var gl = d.Gl;
        Width = desc.Width;
        Height = desc.Height;
        DepthOrLayers = Math.Max(1, desc.Dimension == TextureDimension.Cube ? 6 : desc.DepthOrLayers);
        MipLevels = Math.Max(1, desc.MipLevels);
        Format = desc.Format;
        Usage = desc.Usage;
        Dimension = desc.Dimension;
        Label = desc.Label;
        Target = desc.Dimension switch
        {
            TextureDimension.D2Array => TextureTarget.Texture2DArray,
            TextureDimension.Cube => TextureTarget.TextureCubeMap,
            TextureDimension.CubeArray => TextureTarget.TextureCubeMapArray,   // [shadows]
            TextureDimension.D3 => TextureTarget.Texture3D,
            _ => TextureTarget.Texture2D,
        };
        Id = gl.GenTexture();
        d.Exec.InvalidateTextureUnit(0);
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.BindTexture(Target, Id);
        var (ifmt, fmt, type) = Formats(Format);
        for (int m = 0; m < MipLevels; m++)
        {
            uint w = (uint)Math.Max(1, Width >> m), h = (uint)Math.Max(1, Height >> m);
            switch (Target)
            {
                case TextureTarget.Texture2D:
                    gl.TexImage2D(Target, m, ifmt, w, h, 0, fmt, type, null);
                    break;
                case TextureTarget.TextureCubeMap:
                    for (int f = 0; f < 6; f++)
                        gl.TexImage2D(TextureTarget.TextureCubeMapPositiveX + f, m, ifmt, w, h, 0, fmt, type, null);
                    break;
                default:
                    uint dd = Target == TextureTarget.Texture3D ? (uint)Math.Max(1, DepthOrLayers >> m) : (uint)DepthOrLayers;
                    gl.TexImage3D(Target, m, ifmt, w, h, dd, 0, fmt, type, null);
                    break;
            }
        }
        gl.TexParameter(Target, TextureParameterName.TextureBaseLevel, 0);
        gl.TexParameter(Target, TextureParameterName.TextureMaxLevel, MipLevels - 1);
        // Sampling state comes from sampler objects; these defaults only matter for unsampled targets.
        gl.TexParameter(Target, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
        gl.TexParameter(Target, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
    }

    internal static (InternalFormat ifmt, PixelFormat fmt, PixelType type) Formats(GpuFormat f) => f switch
    {
        GpuFormat.R8Unorm => (InternalFormat.R8, PixelFormat.Red, PixelType.UnsignedByte),
        GpuFormat.RG8Unorm => (InternalFormat.RG8, PixelFormat.RG, PixelType.UnsignedByte),
        GpuFormat.Rgba8UnormSrgb => (InternalFormat.Srgb8Alpha8, PixelFormat.Rgba, PixelType.UnsignedByte),
        GpuFormat.Bgra8Unorm => (InternalFormat.Rgba8, PixelFormat.Bgra, PixelType.UnsignedByte),
        GpuFormat.Bgra8UnormSrgb => (InternalFormat.Srgb8Alpha8, PixelFormat.Bgra, PixelType.UnsignedByte),
        GpuFormat.R16Float => (InternalFormat.R16f, PixelFormat.Red, PixelType.HalfFloat),
        GpuFormat.RG16Float => (InternalFormat.RG16f, PixelFormat.RG, PixelType.HalfFloat),
        GpuFormat.Rgba16Float => (InternalFormat.Rgba16f, PixelFormat.Rgba, PixelType.HalfFloat),
        GpuFormat.R32Float => (InternalFormat.R32f, PixelFormat.Red, PixelType.Float),
        GpuFormat.RG32Float => (InternalFormat.RG32f, PixelFormat.RG, PixelType.Float),
        GpuFormat.Rgba32Float => (InternalFormat.Rgba32f, PixelFormat.Rgba, PixelType.Float),
        GpuFormat.R32Uint => (InternalFormat.R32ui, PixelFormat.RedInteger, PixelType.UnsignedInt),
        GpuFormat.R32Sint => (InternalFormat.R32i, PixelFormat.RedInteger, PixelType.Int),
        GpuFormat.Rgba32Uint => (InternalFormat.Rgba32ui, PixelFormat.RgbaInteger, PixelType.UnsignedInt),
        GpuFormat.Rgb10A2Unorm => (InternalFormat.Rgb10A2, PixelFormat.Rgba, PixelType.UnsignedInt2101010Rev),
        GpuFormat.RG11B10Ufloat => (InternalFormat.R11fG11fB10f, PixelFormat.Rgb, PixelType.UnsignedInt10f11f11fRev),
        GpuFormat.Depth16Unorm => (InternalFormat.DepthComponent16, PixelFormat.DepthComponent, PixelType.UnsignedShort),
        GpuFormat.Depth24Plus => (InternalFormat.DepthComponent24, PixelFormat.DepthComponent, PixelType.UnsignedInt),
        GpuFormat.Depth24PlusStencil8 => (InternalFormat.Depth24Stencil8, PixelFormat.DepthStencil, PixelType.UnsignedInt248),
        GpuFormat.Depth32Float => (InternalFormat.DepthComponent32f, PixelFormat.DepthComponent, PixelType.Float),
        _ => (InternalFormat.Rgba8, PixelFormat.Rgba, PixelType.UnsignedByte),
    };

    public override GpuTextureView View => _view ??= new GlTextureView(this, 0, 0);
    public override GpuTextureView CreateView(TextureDimension dim, int baseMip = 0, int mipCount = 1, int baseLayer = 0, int layerCount = 1) => new GlTextureView(this, baseMip, baseLayer);

    protected override void Release()
    {
        if (Id != 0 && _d != null)
        {
            _d.Gl.DeleteTexture(Id);
            Id = 0;
        }
    }
}

/// <summary>GL 4.1 has no texture views: a view is (texture, base mip, base layer) — enough for render-target
/// attachments; sampling binds the whole texture.</summary>
public sealed class GlTextureView : GpuTextureView
{
    internal GlTextureView(GlTexture t, int mip, int layer)
    {
        Texture = t;
        BaseMip = mip;
        BaseLayer = layer;
    }
    internal GlTexture Tex => (GlTexture)Texture;
    protected override void Release()
    {
    }
}

public sealed class GlSampler : GpuSampler
{
    private readonly GlDevice _d;
    internal uint Id;

    internal GlSampler(GlDevice d, in SamplerDesc s)
    {
        _d = d;
        Desc = s;
        var gl = d.Gl;
        Id = gl.GenSampler();
        static int Wrap(AddressMode a) => a switch
        {
            AddressMode.ClampToEdge => (int)GLEnum.ClampToEdge,
            AddressMode.MirrorRepeat => (int)GLEnum.MirroredRepeat,
            _ => (int)GLEnum.Repeat
        };
        gl.SamplerParameter(Id, SamplerParameterI.WrapS, Wrap(s.AddressU));
        gl.SamplerParameter(Id, SamplerParameterI.WrapT, Wrap(s.AddressV));
        gl.SamplerParameter(Id, SamplerParameterI.WrapR, Wrap(s.AddressW));
        bool mips = s.LodMax > 0;
        GLEnum min = (s.MinFilter, s.MipFilter, mips) switch
        {
            (FilterMode.Linear, _, false) => GLEnum.Linear,
            (FilterMode.Nearest, _, false) => GLEnum.Nearest,
            (FilterMode.Linear, FilterMode.Linear, true) => GLEnum.LinearMipmapLinear,
            (FilterMode.Linear, FilterMode.Nearest, true) => GLEnum.LinearMipmapNearest,
            (FilterMode.Nearest, FilterMode.Linear, true) => GLEnum.NearestMipmapLinear,
            _ => GLEnum.NearestMipmapNearest,
        };
        gl.SamplerParameter(Id, SamplerParameterI.MinFilter, (int)min);
        gl.SamplerParameter(Id, SamplerParameterI.MagFilter, (int)(s.MagFilter == FilterMode.Linear ? GLEnum.Linear : GLEnum.Nearest));
        gl.SamplerParameter(Id, SamplerParameterF.MinLod, s.LodMin);
        gl.SamplerParameter(Id, SamplerParameterF.MaxLod, mips ? s.LodMax : 1000f);
        if (s.Compare is { } c)
        {
            gl.SamplerParameter(Id, SamplerParameterI.CompareMode, (int)GLEnum.CompareRefToTexture);
            gl.SamplerParameter(Id, SamplerParameterI.CompareFunc, (int)GlExecutor.Cmp(c));
        }
        if (s.MaxAnisotropy > 1)
            gl.SamplerParameter(Id, (SamplerParameterF)0x84FE, (float)s.MaxAnisotropy);   // GL_TEXTURE_MAX_ANISOTROPY
    }

    protected override void Release()
    {
        if (Id != 0)
        {
            _d.Gl.DeleteSampler(Id);
            Id = 0;
        }
    }
}

public sealed class GlShaderModule : GpuShaderModule
{
    private readonly GlDevice _d;
    internal uint Id;

    internal GlShaderModule(GlDevice d, ShaderModuleDesc desc)
    {
        _d = d;
        Stage = desc.Stage;
        Label = desc.Label;
        if (desc.Glsl == null)
            throw new ArgumentException($"shader '{desc.Label}': the GL backend needs GLSL");
        var gl = d.Gl;
        Id = gl.CreateShader(desc.Stage == ShaderStage.Vertex ? ShaderType.VertexShader : ShaderType.FragmentShader);
        gl.ShaderSource(Id, desc.Glsl);
        gl.CompileShader(Id);
        gl.GetShader(Id, ShaderParameterName.CompileStatus, out int ok);
        if (ok == 0)
        {
            string log = gl.GetShaderInfoLog(Id);
            gl.DeleteShader(Id);
            Id = 0;
            throw new GpuShaderException($"GL shader '{desc.Label}' ({desc.Stage}) failed to compile: {log}");
        }
    }

    protected override void Release()
    {
        if (Id != 0)
        {
            _d.Gl.DeleteShader(Id);
            Id = 0;
        }
    }
}

public sealed class GpuShaderException : Exception
{
    public GpuShaderException(string m) : base(m) { }
}

public sealed class GlBindGroupLayout : GpuBindGroupLayout
{
    internal GlBindGroupLayout(BindGroupLayoutDesc desc)
    {
        Entries = desc.Entries;
        Label = desc.Label;
    }
    protected override void Release()
    {
    }
}

public sealed class GlBindGroup : GpuBindGroup
{
    internal readonly BindGroupEntry[] Entries;
    internal GlBindGroup(BindGroupDesc desc)
    {
        Layout = desc.Layout;
        Entries = desc.Entries;
        Label = desc.Label;
    }
    protected override void Release()
    {
    }
}

/// <summary>Assigns GL slots to (group, binding): uniform/storage buffers → binding points, textures → texture units,
/// samplers → the unit of the texture with the same GlName (else the k-th sampler pairs with the k-th texture),
/// texel-buffer storage bindings (<see cref="BindGroupLayoutEntry.GlTexels"/>) → a texture unit of their own.</summary>
public sealed class GlPipelineLayout : GpuPipelineLayout
{
    /// <summary>[group][entry index] → binding point (buffers) or texture unit (textures, samplers).</summary>
    internal readonly int[][] Slots;

    internal GlPipelineLayout(GpuBindGroupLayout[] groups)
    {
        Groups = groups;
        Slots = new int[groups.Length][];
        int point = 0, unit = 0;
        for (int g = 0; g < groups.Length; g++)
        {
            var es = groups[g].Entries;
            var slots = Slots[g] = new int[es.Length];
            var texUnits = new List<(string? name, int unit)>();
            for (int i = 0; i < es.Length; i++)
            {
                switch (es[i].Kind)
                {
                    case BindingKind.ReadOnlyStorageBuffer when es[i].GlTexels != GlTexelBuffer.None:
                        slots[i] = unit++;
                        break;   // a buffer texture: a unit, but no sampler pairs with it
                    case BindingKind.UniformBuffer:
                    case BindingKind.StorageBuffer:
                    case BindingKind.ReadOnlyStorageBuffer:
                        slots[i] = point++;
                        break;
                    case BindingKind.Texture:
                    case BindingKind.StorageTexture:
                        slots[i] = unit;
                        texUnits.Add((es[i].GlName, unit));
                        unit++;
                        break;
                    default:
                        slots[i] = -1;
                        break;
                }
            }
            int k = 0;
            for (int i = 0; i < es.Length; i++)
            {
                if (es[i].Kind != BindingKind.Sampler)
                    continue;
                int found = -1;
                if (es[i].GlName != null)
                foreach (var t in texUnits)
                if (t.name == es[i].GlName)
                {
                    found = t.unit;
                    break;
                }
                if (found < 0 && k < texUnits.Count)
                    found = texUnits[k].unit;
                slots[i] = found;
                k++;
            }
        }
    }

    protected override void Release()
    {
    }
}

public sealed class GlRenderPipeline : GpuRenderPipeline
{
    private readonly GlDevice _d;
    internal uint Program;
    internal uint Vao;
    internal readonly RenderPipelineDesc Desc;
    internal readonly PrimitiveType Mode;
    /// <summary>Per vertex-buffer slot, what the VAO's attributes currently point at (buffer id, byte offset).</summary>
    internal readonly (uint buf, long off)[] Pointed;

    private static readonly Dictionary<(uint, uint), (uint prog, int refs)> Programs = new();

    internal GlRenderPipeline(GlDevice d, RenderPipelineDesc desc)
    {
        _d = d;
        Desc = desc;
        Layout = desc.Layout;
        Label = desc.Label;
        var gl = d.Gl;
        uint vs = ((GlShaderModule)desc.Vertex).Id, fs = desc.Fragment is GlShaderModule f ? f.Id : 0;
        if (Programs.TryGetValue((vs, fs), out var e))
        {
            Program = e.prog;
            Programs[(vs, fs)] = (e.prog, e.refs + 1);
        }
        else
        {
            Program = gl.CreateProgram();
            gl.AttachShader(Program, vs);
            if (fs != 0)
                gl.AttachShader(Program, fs);
            gl.LinkProgram(Program);
            gl.GetProgram(Program, ProgramPropertyARB.LinkStatus, out int ok);
            if (ok == 0)
                throw new GpuShaderException($"GL program '{desc.Label}' failed to link: {gl.GetProgramInfoLog(Program)}");
            Programs[(vs, fs)] = (Program, 1);
        }
        // Wire (group, binding) → GL slots by name.
        var pl = (GlPipelineLayout)desc.Layout;
        for (int g = 0; g < pl.Groups.Length; g++)
        {
            var es = pl.Groups[g].Entries;
            for (int i = 0; i < es.Length; i++)
            {
                var en = es[i];
                if (en.GlName == null)
                    continue;
                if (en.Kind is BindingKind.UniformBuffer)
                {
                    uint idx = gl.GetUniformBlockIndex(Program, en.GlName);
                    if (idx != uint.MaxValue)
                        gl.UniformBlockBinding(Program, idx, (uint)pl.Slots[g][i]);
                }
                else if (en.Kind is BindingKind.Texture || (en.Kind is BindingKind.ReadOnlyStorageBuffer && en.GlTexels != GlTexelBuffer.None))
                {
                    int loc = gl.GetUniformLocation(Program, en.GlName);
                    if (loc >= 0)
                        gl.ProgramUniform1(Program, loc, pl.Slots[g][i]);
                }
            }
        }
        Mode = desc.Topology switch
        {
            PrimitiveTopology.TriangleStrip => PrimitiveType.TriangleStrip,
            PrimitiveTopology.LineList => PrimitiveType.Lines,
            PrimitiveTopology.LineStrip => PrimitiveType.LineStrip,
            PrimitiveTopology.PointList => PrimitiveType.Points,
            _ => PrimitiveType.Triangles,
        };
        // A VAO per pipeline: attribute formats are fixed here; buffers are pointed at draw time.
        Vao = gl.GenVertexArray();
        gl.BindVertexArray(Vao);
        foreach (var vb in desc.VertexBuffers)
            foreach (var a in vb.Attributes)
            {
                gl.EnableVertexAttribArray((uint)a.Location);
                // Stride 0 = a constant attribute: GL reads stride 0 as "tightly packed", so freeze it with a huge divisor.
                gl.VertexAttribDivisor((uint)a.Location, vb.Stride == 0 ? (uint)int.MaxValue : vb.StepMode == VertexStepMode.Instance ? 1u : 0u);
            }
        gl.BindVertexArray(0);
        d.Exec.InvalidateVao();
        Pointed = new (uint, long)[desc.VertexBuffers.Length];
        for (int i = 0; i < Pointed.Length; i++)
            Pointed[i] = (uint.MaxValue, -1);
    }

    protected override void Release()
    {
        var gl = _d.Gl;
        if (Vao != 0)
        {
            gl.DeleteVertexArray(Vao);
            Vao = 0;
        }
        uint vs = ((GlShaderModule)Desc.Vertex).Id, fs = Desc.Fragment is GlShaderModule f ? f.Id : 0;
        if (Programs.TryGetValue((vs, fs), out var e))
        {
            if (e.refs <= 1)
            {
                gl.DeleteProgram(e.prog);
                Programs.Remove((vs, fs));
            }
            else
                Programs[(vs, fs)] = (e.prog, e.refs - 1);
        }
        Program = 0;
    }
}

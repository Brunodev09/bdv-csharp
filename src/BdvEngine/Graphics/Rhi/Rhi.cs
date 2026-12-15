using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine.Rhi;

// [webgpu] The render hardware interface: a thin, WebGPU-shaped abstraction with two backends —
//   WebGpu (wgpu-native on Metal/Vulkan/D3D12, Graphics/Rhi/WebGpu) and Gl (OpenGL 4.1, Graphics/Rhi/Gl).
// Design notes, conventions and the migration plan: docs/WEBGPU.md.
//
// Conventions every backend honours (so one renderer runs on both unchanged):
//  * Images are stored GL-style: row 0 is the BOTTOM row. Clip space is GL's (y up, z in [-1, 1]); the WebGPU backend's
//    shaders end with gl_Position.y = -y, z = (z + w) / 2 (the GLSL translator adds it; hand-written WGSL calls
//    bdv_clip()), and its pipelines flip the front face to match. gl_FragCoord, dFdy, viewports (y from the bottom),
//    render-target sampling and readback are therefore identical to GL. A surface present flips back (GpuPresenter).
//  * Bind groups: group N in a pipeline layout = descriptor set N. GL maps (group, binding) to uniform-block binding
//    points / texture units through the GlName of each layout entry (see GlDevice).
//  * Uniform data lives in std140 uniform blocks written through a per-frame ring (UniformRing) and bound with dynamic
//    offsets: one ring write + one SetBindGroup per changed block per draw, on both backends.
//  * Lifetimes: every object is IDisposable; Dispose releases the backend handle immediately. Work already submitted
//    keeps what it uses alive (wgpu tracks submissions; GL defers deletion), so no frame-delayed delete queue is needed.
//  * Command encoders record; nothing reaches the GPU until GpuDevice.Submit. Encoders and render-bundle encoders may
//    be recorded on worker threads (one encoder per thread); Submit happens on the device's thread.

/// <summary>The engine's GPU backend. [wave 4] <see cref="Auto"/> (the engine's default when nothing selects one):
/// WebGPU when it can start on this machine, else OpenGL with one log line (<c>Engine.Run</c> probes first; docs/WEBGPU.md §14).
/// <see cref="Gl"/> / <see cref="WebGpu"/> are explicit choices: no probe for GL, no fallback for WebGPU (it fails loudly).</summary>
public enum GraphicsBackend
{
    Gl, WebGpu, Auto
}

public enum GpuFormat
{
    Undefined,
    R8Unorm, RG8Unorm, Rgba8Unorm, Rgba8UnormSrgb, Bgra8Unorm, Bgra8UnormSrgb,
    R16Float, RG16Float, Rgba16Float,
    R32Float, RG32Float, Rgba32Float,
    R32Uint, R32Sint, Rgba32Uint,
    Rgb10A2Unorm, RG11B10Ufloat,
    Depth16Unorm, Depth24Plus, Depth24PlusStencil8, Depth32Float,
}

[Flags]
public enum BufferUsage
{
    None = 0, Vertex = 1, Index = 2, Uniform = 4, Storage = 8, Indirect = 16, CopySrc = 32, CopyDst = 64, MapRead = 128, MapWrite = 256,
    /// <summary>[wave 3] Destination of <see cref="GpuCommandEncoder.ResolveQuerySet"/>.</summary>
    QueryResolve = 512,
}

[Flags]
public enum TextureUsage
{
    None = 0, Sampled = 1, RenderTarget = 2, Storage = 4, CopySrc = 8, CopyDst = 16
}

public enum TextureDimension
{
    D2, D2Array, Cube, D3, /* [shadows] cube-map arrays (point-light shadows) */ CubeArray
}

public enum VertexFormat
{
    Float32, Float32x2, Float32x3, Float32x4,
    Uint32, Uint32x2, Uint32x3, Uint32x4,
    Sint32, Sint32x2, Sint32x3, Sint32x4,
    Unorm8x4, Uint8x4,
    // [malleus-perf] compact vertex formats (Mesh.GpuFormat: packed normals / tangents, 16-bit and half-float UVs, 8-bit colours)
    Snorm8x4, Unorm16x2, Unorm16x4, Snorm16x2, Snorm16x4, Float16x2, Float16x4,
}

public enum VertexStepMode
{
    Vertex, Instance
}
public enum IndexFormat
{
    Uint16, Uint32
}
public enum PrimitiveTopology
{
    TriangleList, TriangleStrip, LineList, LineStrip, PointList
}
public enum CullMode
{
    None, Front, Back
}
/// <summary>Front-face winding in GL terms (as the mesh was authored). Backends account for their own clip conventions.</summary>
public enum FrontFace
{
    Ccw, Cw
}
public enum CompareFunction
{
    Never, Less, Equal, LessEqual, Greater, NotEqual, GreaterEqual, Always
}
public enum GpuBlendFactor
{
    Zero, One, Src, OneMinusSrc, SrcAlpha, OneMinusSrcAlpha, Dst, OneMinusDst, DstAlpha, OneMinusDstAlpha, SrcAlphaSaturated, Constant, OneMinusConstant
}
public enum BlendOperation
{
    Add, Subtract, ReverseSubtract, Min, Max
}
public enum FilterMode
{
    Nearest, Linear
}
public enum AddressMode
{
    Repeat, ClampToEdge, MirrorRepeat
}
public enum LoadAction
{
    Load, Clear
}
public enum StoreAction
{
    Store, Discard
}
/// <summary>[wave 3] Stencil operations (WebGPU's names; GL: KEEP, ZERO, REPLACE, INVERT, INCR, DECR, INCR_WRAP, DECR_WRAP).</summary>
public enum GpuStencilOperation
{
    Keep, Zero, Replace, Invert, IncrementClamp, DecrementClamp, IncrementWrap, DecrementWrap
}
/// <summary>[wave 3] Polygon rasterisation (GL glPolygonMode; WebGPU: wgpu-native's PolygonModeLine feature).</summary>
public enum GpuPolygonMode
{
    Fill, Line
}

[Flags]
public enum ShaderStage
{
    None = 0, Vertex = 1, Fragment = 2, Compute = 4, VertexFragment = 3
}

public enum BindingKind
{
    UniformBuffer, StorageBuffer, ReadOnlyStorageBuffer, Texture, Sampler, StorageTexture
}
public enum TextureSampleType
{
    Float, UnfilterableFloat, Depth, Sint, Uint
}
public enum SamplerBindingType
{
    Filtering, NonFiltering, Comparison
}
/// <summary>GL backend: a read-only storage buffer that GL 4.1 GLSL reads as a buffer texture (<c>samplerBuffer</c>,
/// <c>isamplerBuffer</c>, <c>usamplerBuffer</c>) of 4-component 32-bit texels (GL_RGBA32F / RGBA32I / RGBA32UI).</summary>
public enum GlTexelBuffer
{
    None, Float4, Sint4, Uint4
}

// ── descriptors ──────────────────────────────────────────────────────────────────────────────────────────────────

public struct BufferDesc
{
    public ulong Size;
    public BufferUsage Usage;
    public string? Label;
    public BufferDesc(ulong size, BufferUsage usage, string? label = null)
    {
        Size = size;
        Usage = usage;
        Label = label;
    }
}

public struct TextureDesc
{
    public int Width, Height;
    /// <summary>Array layers (6 for a cube) or depth for 3D.</summary>
    public int DepthOrLayers;
    public int MipLevels;
    public GpuFormat Format;
    public TextureUsage Usage;
    public TextureDimension Dimension;
    public int SampleCount;
    public string? Label;

    public static TextureDesc D2(int w, int h, GpuFormat f, TextureUsage u, int mips = 1, string? label = null)
        => new()
        {
            Width = w,
            Height = h,
            DepthOrLayers = 1,
            MipLevels = mips,
            Format = f,
            Usage = u,
            Dimension = TextureDimension.D2,
            SampleCount = 1,
            Label = label
        };
}

public struct SamplerDesc
{
    public FilterMode MinFilter, MagFilter, MipFilter;
    public AddressMode AddressU, AddressV, AddressW;
    public float LodMin, LodMax;
    /// <summary>Non-null → a comparison sampler (shadow lookups).</summary>
    public CompareFunction? Compare;
    public int MaxAnisotropy;

    public static SamplerDesc Linear(AddressMode a = AddressMode.Repeat, bool mips = true) => new()
    {
        MinFilter = FilterMode.Linear,
        MagFilter = FilterMode.Linear,
        MipFilter = mips ? FilterMode.Linear : FilterMode.Nearest,
        AddressU = a,
        AddressV = a,
        AddressW = a,
        LodMin = 0,
        LodMax = mips ? 32 : 0,
        MaxAnisotropy = 1,
    };
    public static SamplerDesc Nearest(AddressMode a = AddressMode.ClampToEdge) => new()
    {
        MinFilter = FilterMode.Nearest,
        MagFilter = FilterMode.Nearest,
        MipFilter = FilterMode.Nearest,
        AddressU = a,
        AddressV = a,
        AddressW = a,
        LodMin = 0,
        LodMax = 0,
        MaxAnisotropy = 1,
    };
}

/// <summary>Source of one shader stage. Each backend takes the flavour it understands: WebGPU → <see cref="Wgsl"/> or
/// <see cref="Spirv"/>; GL → <see cref="Glsl"/> (GLSL 410 core). Supply what the target backend needs (the GLSL
/// translator produces both a SPIR-V and a GL flavour from one GL-style program).</summary>
public sealed class ShaderModuleDesc
{
    public ShaderStage Stage;
    public string? Wgsl;
    public byte[]? Spirv;
    public string? Glsl;
    public string EntryPoint = "main";
    public string? Label;
}

public struct BindGroupLayoutEntry
{
    public int Binding;
    public ShaderStage Visibility;
    public BindingKind Kind;
    /// <summary>Uniform / storage buffers: bound with a dynamic offset (SetBindGroup's offsets, in entry order).</summary>
    public bool HasDynamicOffset;
    public ulong MinBindingSize;
    public TextureSampleType SampleType;
    public TextureDimension ViewDimension;
    /// <summary>A multisampled texture (WGSL <c>texture_multisampled_2d</c> / <c>texture_depth_multisampled_2d</c>).</summary>
    public bool Multisampled;
    public SamplerBindingType SamplerType;
    public GpuFormat StorageFormat;
    /// <summary>GL backend: the GLSL name this binding stands for (a uniform block name, the sampler uniform a
    /// texture/sampler pair feeds, or the <c>samplerBuffer</c> a texel-buffer storage binding feeds). Ignored by WebGPU.</summary>
    public string? GlName;
    /// <summary>GL backend: this read-only storage buffer is read by the GLSL as a buffer texture (GlName = its
    /// <c>samplerBuffer</c>) on a texture unit of its own, the whole buffer from offset 0 (GL 4.1 has no storage buffers
    /// and no glTexBufferRange). Ignored by WebGPU.</summary>
    public GlTexelBuffer GlTexels;

    public static BindGroupLayoutEntry Uniform(int binding, ShaderStage vis, bool dynamic = false, ulong minSize = 0, string? glName = null)
        => new()
        {
            Binding = binding,
            Visibility = vis,
            Kind = BindingKind.UniformBuffer,
            HasDynamicOffset = dynamic,
            MinBindingSize = minSize,
            GlName = glName
        };
    public static BindGroupLayoutEntry Storage(int binding, ShaderStage vis, bool readOnly = true, bool dynamic = false, string? glName = null)
        => new()
        {
            Binding = binding,
            Visibility = vis,
            Kind = readOnly ? BindingKind.ReadOnlyStorageBuffer : BindingKind.StorageBuffer,
            HasDynamicOffset = dynamic,
            GlName = glName
        };
    /// <summary>A read-only storage buffer of 16-byte texels: a storage binding on WebGPU, the buffer texture
    /// <paramref name="glName"/> (<c>samplerBuffer</c>) on GL.</summary>
    public static BindGroupLayoutEntry TexelStorage(int binding, ShaderStage vis, GlTexelBuffer texels, string glName)
        => new()
        {
            Binding = binding,
            Visibility = vis,
            Kind = BindingKind.ReadOnlyStorageBuffer,
            GlName = glName,
            GlTexels = texels
        };
    public static BindGroupLayoutEntry Texture(int binding, ShaderStage vis, TextureSampleType type = TextureSampleType.Float, TextureDimension dim = TextureDimension.D2, string? glName = null)
        => new()
        {
            Binding = binding,
            Visibility = vis,
            Kind = BindingKind.Texture,
            SampleType = type,
            ViewDimension = dim,
            GlName = glName
        };
    public static BindGroupLayoutEntry Sampler(int binding, ShaderStage vis, SamplerBindingType type = SamplerBindingType.Filtering, string? glName = null)
        => new()
        {
            Binding = binding,
            Visibility = vis,
            Kind = BindingKind.Sampler,
            SamplerType = type,
            GlName = glName
        };
}

public sealed class BindGroupLayoutDesc
{
    public BindGroupLayoutEntry[] Entries = Array.Empty<BindGroupLayoutEntry>();
    public string? Label;
}

public struct BindGroupEntry
{
    public int Binding;
    public GpuBuffer? Buffer;
    public ulong Offset, Size;
    public GpuTextureView? View;
    public GpuSampler? Sampler;

    public static BindGroupEntry Buf(int binding, GpuBuffer b, ulong offset = 0, ulong size = 0) => new() { Binding = binding, Buffer = b, Offset = offset, Size = size == 0 ? b.Size - offset : size };
    public static BindGroupEntry Tex(int binding, GpuTextureView v) => new() { Binding = binding, View = v };
    public static BindGroupEntry Samp(int binding, GpuSampler s) => new() { Binding = binding, Sampler = s };
}

public sealed class BindGroupDesc
{
    public GpuBindGroupLayout Layout = null!;
    public BindGroupEntry[] Entries = Array.Empty<BindGroupEntry>();
    public string? Label;
}

public struct VertexAttribute
{
    public int Location;
    public VertexFormat Format;
    public int Offset;
    public VertexAttribute(int location, VertexFormat format, int offset)
    {
        Location = location;
        Format = format;
        Offset = offset;
    }
}

public sealed class VertexBufferLayout
{
    /// <summary>Bytes between elements. 0 = every vertex/instance reads element 0 (a constant attribute — how GL's
    /// generic attribute defaults are emulated).</summary>
    public int Stride;
    public VertexStepMode StepMode;
    public VertexAttribute[] Attributes = Array.Empty<VertexAttribute>();
}

public struct GpuBlendComponent
{
    public GpuBlendFactor Src, Dst;
    public BlendOperation Op;
    public GpuBlendComponent(GpuBlendFactor src, GpuBlendFactor dst, BlendOperation op = BlendOperation.Add)
    {
        Src = src;
        Dst = dst;
        Op = op;
    }
}

public struct GpuBlendState
{
    public GpuBlendComponent Color, Alpha;
    public static GpuBlendState AlphaBlend => new() { Color = new(GpuBlendFactor.SrcAlpha, GpuBlendFactor.OneMinusSrcAlpha), Alpha = new(GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha) };
    public static GpuBlendState Additive => new() { Color = new(GpuBlendFactor.SrcAlpha, GpuBlendFactor.One), Alpha = new(GpuBlendFactor.One, GpuBlendFactor.One) };
    public static GpuBlendState Premultiplied => new() { Color = new(GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha), Alpha = new(GpuBlendFactor.One, GpuBlendFactor.OneMinusSrcAlpha) };
}

public struct ColorTargetState
{
    public GpuFormat Format;
    public GpuBlendState? Blend;
    /// <summary>RGBA write mask bits (1 R, 2 G, 4 B, 8 A); 0 is read as all. [phase B] Set bit 0x10 to make the low bits
    /// exact: <c>0x10</c> alone = no colour writes (GL <c>glColorMask(false, false, false, false)</c>).</summary>
    public int WriteMask;
    public ColorTargetState(GpuFormat f, GpuBlendState? blend = null)
    {
        Format = f;
        Blend = blend;
        WriteMask = 0xF;
    }
}

public struct DepthStencilState
{
    public GpuFormat Format;
    public bool DepthWrite;
    public CompareFunction DepthCompare;
    public int DepthBias;
    public float DepthBiasSlopeScale, DepthBiasClamp;
    /// <summary>[wave 3] The stencil test is on (front / back face states, masks); off = always pass, never write.</summary>
    public bool StencilEnabled;
    public StencilFaceState StencilFront, StencilBack;
    public uint StencilReadMask, StencilWriteMask;
    public DepthStencilState(GpuFormat f, bool write = true, CompareFunction cmp = CompareFunction.LessEqual)
    {
        Format = f;
        DepthWrite = write;
        DepthCompare = cmp;
        DepthBias = 0;
        DepthBiasSlopeScale = 0;
        DepthBiasClamp = 0;
        StencilEnabled = false;
        StencilFront = StencilBack = StencilFaceState.Keep;
        StencilReadMask = 0xFF;
        StencilWriteMask = 0;
    }
}

/// <summary>[wave 3] One face's stencil test: compare (reference & readMask) against (stencil & readMask), then the op for
/// stencil fail / depth fail / pass. The reference is dynamic state (<see cref="GpuRenderPass.SetStencilReference"/>).</summary>
public struct StencilFaceState
{
    public CompareFunction Compare;
    public GpuStencilOperation FailOp, DepthFailOp, PassOp;
    public StencilFaceState(CompareFunction compare, GpuStencilOperation fail, GpuStencilOperation depthFail, GpuStencilOperation pass)
    {
        Compare = compare;
        FailOp = fail;
        DepthFailOp = depthFail;
        PassOp = pass;
    }
    public static StencilFaceState Keep => new(CompareFunction.Always, GpuStencilOperation.Keep, GpuStencilOperation.Keep, GpuStencilOperation.Keep);
}

public sealed class RenderPipelineDesc
{
    public GpuPipelineLayout Layout = null!;
    public GpuShaderModule Vertex = null!;
    public GpuShaderModule? Fragment;
    public VertexBufferLayout[] VertexBuffers = Array.Empty<VertexBufferLayout>();
    public PrimitiveTopology Topology = PrimitiveTopology.TriangleList;
    /// <summary>[wave 2] Strip topologies drawn with an index buffer: its format (WebGPU requires the pipeline to name it;
    /// null for list topologies and non-indexed strips). GL ignores it (no primitive restart).</summary>
    public IndexFormat? StripIndexFormat;
    public CullMode Cull = CullMode.Back;
    public FrontFace FrontFace = FrontFace.Ccw;
    public ColorTargetState[] ColorTargets = Array.Empty<ColorTargetState>();
    public DepthStencilState? DepthStencil;
    public int SampleCount = 1;
    /// <summary>[wave 3] Line = wireframe (needs <see cref="GpuCapabilities.PolygonModeLine"/>).</summary>
    public GpuPolygonMode PolygonMode;
    /// <summary>Alpha to coverage (GL SAMPLE_ALPHA_TO_COVERAGE): colour target 0's alpha sets the covered samples of a
    /// multisampled target (ignored when <see cref="SampleCount"/> is 1).</summary>
    public bool AlphaToCoverage;
    public string? Label;
}

public sealed class ComputePipelineDesc
{
    public GpuPipelineLayout Layout = null!;
    public GpuShaderModule Module = null!;
    public string? Label;
}

public struct ColorAttachment
{
    public GpuTextureView View;
    public GpuTextureView? Resolve;
    public LoadAction Load;
    public StoreAction Store;
    public Vector4 ClearColor;
    public ColorAttachment(GpuTextureView view, LoadAction load = LoadAction.Clear, Vector4 clear = default, StoreAction store = StoreAction.Store)
    {
        View = view;
        Resolve = null;
        Load = load;
        Store = store;
        ClearColor = clear;
    }
}

public struct DepthAttachment
{
    public GpuTextureView View;
    public LoadAction Load;
    public StoreAction Store;
    public float ClearDepth;
    public bool ReadOnly;
    /// <summary>[wave 3] Stencil aspect of a depth-stencil view: null = cleared to 0 every pass (the behaviour before wave 3),
    /// else loaded / cleared to <see cref="ClearStencil"/>. Ignored for formats without stencil.</summary>
    public LoadAction? StencilLoad;
    public uint ClearStencil;
    public DepthAttachment(GpuTextureView view, LoadAction load = LoadAction.Clear, float clear = 1f, StoreAction store = StoreAction.Store)
    {
        View = view;
        Load = load;
        Store = store;
        ClearDepth = clear;
        ReadOnly = false;
        StencilLoad = null;
        ClearStencil = 0;
    }
}

public sealed class RenderPassDesc
{
    public ColorAttachment[] Color = Array.Empty<ColorAttachment>();
    public DepthAttachment? Depth;
    /// <summary>[wave 3] GPU timestamps written at the start / end of the pass into <see cref="Timestamps"/> (index -1 = none;
    /// needs <see cref="GpuCapabilities.TimestampQuery"/>).</summary>
    public GpuQuerySet? Timestamps;
    public int TimestampBegin = -1, TimestampEnd = -1;
    public string? Label;
}

public sealed class RenderBundleEncoderDesc
{
    public GpuFormat[] ColorFormats = Array.Empty<GpuFormat>();
    public GpuFormat DepthFormat;
    public int SampleCount = 1;
    public bool DepthReadOnly;
    public string? Label;
}

/// <summary>What a device can do. Code paths branch on these, never on the backend type.</summary>
public sealed class GpuCapabilities
{
    public string Backend = "", Adapter = "";
    /// <summary>Compute shaders + storage buffers (WebGPU yes; GL 4.1 on macOS no).</summary>
    public bool Compute;
    /// <summary>Indirect draws whose arguments carry a non-zero firstInstance.</summary>
    public bool IndirectFirstInstance;
    /// <summary>Many indirect draws in one call (wgpu native MULTI_DRAW_INDIRECT; GL 4.1 loops).</summary>
    public bool MultiDrawIndirect;
    /// <summary>firstInstance in direct draws (GL 4.1 emulates it by offsetting instance-rate vertex buffers).</summary>
    public bool FirstInstance;
    /// <summary>Command recording on worker threads executes in parallel (WebGPU); GL records on any thread but
    /// replays everything on the GL thread at Submit.</summary>
    public bool ParallelEncoding;
    /// <summary>[phase B] r32float / rg32float / rgba32float textures can be sampled with a filtering sampler (WebGPU feature
    /// <c>float32-filterable</c>; GL always).</summary>
    public bool Float32Filterable;
    /// <summary>[wave 3] Timestamp query sets + pass timestamp writes (<see cref="GpuDevice.CreateTimestampQuerySet"/>).</summary>
    public bool TimestampQuery;
    /// <summary>[wave 3] <see cref="GpuPolygonMode.Line"/> pipelines (WebGPU: wgpu-native PolygonModeLine; GL: glPolygonMode).</summary>
    public bool PolygonModeLine;
    /// <summary>[wave 3] Sample counts render targets may use besides 1 (WebGPU guarantees 4).</summary>
    public int[] MultisampleCounts = { 4 };
    public int MinUniformBufferOffsetAlignment = 256;
    public int MinStorageBufferOffsetAlignment = 256;
    public long MaxUniformBufferBindingSize = 65536;
    public int MaxTextureSize = 8192;
    public int MaxColorAttachments = 8;
    public int MaxBindGroups = 4;
    /// <summary>Vertex buffers one pipeline may read (WebGPU guarantees 8; Metal adapters offer up to 31).</summary>
    public int MaxVertexBuffers = 8;
    /// <summary>[integration] Per shader stage: sampled textures and samplers a pipeline may bind (WebGPU's defaults are 16 /
    /// 16; the device requests the adapter's — Apple GPUs: 128 / 16; GL 4.1: 16 texture image units).</summary>
    public int MaxSampledTexturesPerStage = 16, MaxSamplersPerStage = 16;
}

// ── objects ───────────────────────────────────────────────────────────────────────────────────────────────────────

public abstract class GpuObject : IDisposable
{
    public string? Label
    {
        get; protected init;
    }
    public bool IsDisposed
    {
        get; private set;
    }
    public void Dispose()
    {
        if (IsDisposed)
            return;
        IsDisposed = true;
        Release();
        GC.SuppressFinalize(this);
    }
    protected abstract void Release();
}

public abstract class GpuBuffer : GpuObject
{
    public ulong Size
    {
        get; protected init;
    }
    public BufferUsage Usage
    {
        get; protected init;
    }
}

public abstract class GpuTexture : GpuObject
{
    public int Width
    {
        get; protected init;
    }
    public int Height
    {
        get; protected init;
    }
    public int DepthOrLayers
    {
        get; protected init;
    }
    public int MipLevels
    {
        get; protected init;
    }
    public GpuFormat Format
    {
        get; protected init;
    }
    public TextureUsage Usage
    {
        get; protected init;
    }
    public TextureDimension Dimension
    {
        get; protected init;
    }
    /// <summary>[wave 3] Samples per texel (1, or 4 for a multisampled render target).</summary>
    public int SampleCount { get; protected init; } = 1;
    /// <summary>[wyrdmark-perf-render] Counts what may have changed this depth texture through the GL emulation (draws with depth
    /// writes into a pass it is the depth attachment of, clears, depth blits / copies into it): equal before and after a
    /// stretch = its depth is unchanged (the frame pipeline then skips re-grabbing it).</summary>
    internal long DepthWrites;
    /// <summary>The whole-resource view (all mips/layers, natural dimension).</summary>
    public abstract GpuTextureView View
    {
        get;
    }
    /// <summary>A view of one mip/layer range (render to one cube face, sample one layer, ...).</summary>
    public abstract GpuTextureView CreateView(TextureDimension dim, int baseMip = 0, int mipCount = 1, int baseLayer = 0, int layerCount = 1);
}

public abstract class GpuTextureView : GpuObject
{
    public GpuTexture Texture { get; protected init; } = null!;
    public int BaseMip
    {
        get; protected init;
    }
    public int BaseLayer
    {
        get; protected init;
    }
    public int Width => Math.Max(1, Texture.Width >> BaseMip);
    public int Height => Math.Max(1, Texture.Height >> BaseMip);
}

/// <summary>[phase B] <see cref="Desc"/>: what the sampler was created with (bind-time adaptation: a filtering sampler bound
/// to a non-filtering slot gets its nearest twin).</summary>
public abstract class GpuSampler : GpuObject
{
    public SamplerDesc Desc
    {
        get; protected init;
    }
}
public abstract class GpuShaderModule : GpuObject
{
    public ShaderStage Stage
    {
        get; protected init;
    }
}
public abstract class GpuBindGroupLayout : GpuObject
{
    public BindGroupLayoutEntry[] Entries { get; protected init; } = Array.Empty<BindGroupLayoutEntry>();
}
public abstract class GpuBindGroup : GpuObject
{
    public GpuBindGroupLayout Layout { get; protected init; } = null!;
}
public abstract class GpuPipelineLayout : GpuObject
{
    public GpuBindGroupLayout[] Groups { get; protected init; } = Array.Empty<GpuBindGroupLayout>();
}
public abstract class GpuRenderPipeline : GpuObject
{
    public GpuPipelineLayout Layout { get; protected init; } = null!;
}
public abstract class GpuComputePipeline : GpuObject
{
    public GpuPipelineLayout Layout { get; protected init; } = null!;
}
public abstract class GpuCommandBuffer : GpuObject
{
}
public abstract class GpuRenderBundle : GpuObject
{
}
/// <summary>[wave 3] A set of <see cref="Count"/> GPU timestamp slots (written by passes, resolved into a buffer as u64 ticks;
/// × <see cref="GpuDevice.TimestampPeriodNs"/> = ns).</summary>
public abstract class GpuQuerySet : GpuObject
{
    public int Count
    {
        get; protected init;
    }
}

/// <summary>[wave 3] A reusable, allocation-free, non-blocking readback: copy into <see cref="Staging"/> (MapRead + CopyDst,
/// <see cref="Capacity"/> bytes) in an encoder, submit it, then <see cref="BeginMap"/>; <see cref="Poll"/> until true and read
/// <see cref="Data"/> (valid until the next <see cref="BeginMap"/>).</summary>
public abstract class GpuReadback : GpuObject
{
    public ulong Capacity
    {
        get; protected init;
    }
    public abstract GpuBuffer Staging
    {
        get;
    }
    /// <summary>Map the first <paramref name="size"/> bytes once the work submitted so far has finished.</summary>
    public abstract void BeginMap(ulong size);
    /// <summary>True once mapped and copied out (or failed); drives the device without waiting.</summary>
    public abstract bool Poll();
    public abstract ReadOnlySpan<byte> Data
    {
        get;
    }
    public bool Busy
    {
        get; protected set;
    }
}

/// <summary>[wyrdmark-perf-render] A recycled upload buffer (MapWrite | CopySrc) the CPU writes straight into — no
/// queue.writeBuffer, whose data wgpu stages in a buffer it creates for that one call. While <see cref="Ready"/> (mapped)
/// write <see cref="Bytes"/>, <see cref="Seal"/> (unmap) before submitting the copies that read it, and <see cref="Recall"/> right
/// after that submit: the map completes once the GPU is done with it, and it is <see cref="Ready"/> again.</summary>
public abstract class GpuUploadChunk : GpuObject
{
    public ulong Capacity
    {
        get; protected init;
    }
    public abstract GpuBuffer Buffer
    {
        get;
    }
    /// <summary>Mapped and writable (checks a map started by <see cref="Recall"/> without driving the device).</summary>
    public abstract bool Ready
    {
        get;
    }
    /// <summary>The mapped bytes (only while <see cref="Ready"/>).</summary>
    public abstract Span<byte> Bytes
    {
        get;
    }
    /// <summary>Unmap: the GPU may read it (call before the submit).</summary>
    public abstract void Seal();
    /// <summary>Map again for writing once the work submitted so far has finished (call after the submit that reads it).</summary>
    public abstract void Recall();
}

/// <summary>[wave 3] A buffer readback in flight (<see cref="GpuDevice.ReadBufferAsync"/>): <see cref="Poll"/> until true, then
/// <see cref="Data"/>. Never blocks.</summary>
public abstract class GpuPendingRead
{
    /// <summary>True once the data has arrived (drives the device without waiting).</summary>
    public abstract bool Poll();
    /// <summary>The bytes (null until <see cref="Poll"/> returned true, or on failure).</summary>
    public byte[]? Data
    {
        get; protected set;
    }
    public bool Failed
    {
        get; protected set;
    }
}

/// <summary>Draw-recording calls shared by render passes and render bundles.</summary>
public abstract class GpuRenderCommands
{
    public abstract void SetPipeline(GpuRenderPipeline pipeline);
    public abstract void SetBindGroup(int index, GpuBindGroup group, ReadOnlySpan<uint> dynamicOffsets);
    public void SetBindGroup(int index, GpuBindGroup group) => SetBindGroup(index, group, ReadOnlySpan<uint>.Empty);
    public void SetBindGroup(int index, GpuBindGroup group, uint dynamicOffset)
    {
        Span<uint> o = stackalloc uint[1];
        o[0] = dynamicOffset;
        SetBindGroup(index, group, o);
    }
    public abstract void SetVertexBuffer(int slot, GpuBuffer buffer, ulong offset = 0, ulong size = ulong.MaxValue);
    public abstract void SetIndexBuffer(GpuBuffer buffer, IndexFormat format, ulong offset = 0, ulong size = ulong.MaxValue);
    public abstract void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0);
    public abstract void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0);
    public abstract void DrawIndirect(GpuBuffer args, ulong offset);
    public abstract void DrawIndexedIndirect(GpuBuffer args, ulong offset);
}

public abstract class GpuRenderPass : GpuRenderCommands
{
    /// <summary>GL convention: (x, y) is the bottom-left corner.</summary>
    public abstract void SetViewport(float x, float y, float w, float h, float minDepth = 0, float maxDepth = 1);
    public abstract void SetScissor(int x, int y, int w, int h);
    public abstract void SetBlendConstant(Vector4 c);
    /// <summary>[wave 3] The stencil reference value of the following draws (dynamic state).</summary>
    public virtual void SetStencilReference(uint reference)
    {
    }
    /// <summary><paramref name="count"/> consecutive DrawIndexedIndirect records (20 bytes each) in one call.</summary>
    public abstract void MultiDrawIndexedIndirect(GpuBuffer args, ulong offset, int count);
    public abstract void ExecuteBundles(ReadOnlySpan<GpuRenderBundle> bundles);
    public abstract void End();
}

public abstract class GpuComputePass
{
    public abstract void SetPipeline(GpuComputePipeline pipeline);
    public abstract void SetBindGroup(int index, GpuBindGroup group, ReadOnlySpan<uint> dynamicOffsets);
    public void SetBindGroup(int index, GpuBindGroup group) => SetBindGroup(index, group, ReadOnlySpan<uint>.Empty);
    public abstract void Dispatch(int x, int y = 1, int z = 1);
    public abstract void DispatchIndirect(GpuBuffer args, ulong offset);
    public abstract void End();
}

public abstract class GpuRenderBundleEncoder : GpuRenderCommands
{
    public abstract GpuRenderBundle Finish();
}

public abstract class GpuCommandEncoder
{
    public abstract GpuRenderPass BeginRenderPass(RenderPassDesc desc);
    public abstract GpuComputePass BeginComputePass(string? label = null);
    /// <summary>[wave 3] A compute pass that writes GPU timestamps at its start / end (index -1 = none). An empty one is a
    /// cheap "now" marker after the work recorded before it.</summary>
    public virtual GpuComputePass BeginComputePass(string? label, GpuQuerySet? timestamps, int begin, int end) => BeginComputePass(label);
    public abstract void CopyBufferToBuffer(GpuBuffer src, ulong srcOffset, GpuBuffer dst, ulong dstOffset, ulong size);
    public abstract void ClearBuffer(GpuBuffer buffer, ulong offset = 0, ulong size = ulong.MaxValue);
    public abstract void CopyTextureToTexture(GpuTexture src, GpuTexture dst, int width, int height, int srcMip = 0, int dstMip = 0, int srcLayer = 0, int dstLayer = 0);
    /// <summary>[malleus-perf2] Copy <paramref name="layers"/> array layers of one mip level at once (WebGPU: one command).</summary>
    public virtual void CopyTextureLayers(GpuTexture src, GpuTexture dst, int width, int height, int srcMip, int dstMip, int layers)
    {
        for (int l = 0; l < layers; l++)
            CopyTextureToTexture(src, dst, width, height, srcMip, dstMip, l, l);
    }
    /// <summary>[wave 3] Resolve <paramref name="count"/> timestamp slots from <paramref name="first"/> into
    /// <paramref name="dst"/> (8 bytes each; the buffer needs <c>QueryResolve</c> usage, <paramref name="offset"/> 256-aligned).</summary>
    public virtual void ResolveQuerySet(GpuQuerySet set, int first, int count, GpuBuffer dst, ulong offset) => throw new NotSupportedException("timestamp queries");
    public abstract GpuCommandBuffer Finish();
    /// <summary>[malleus-perf] True while a render or compute pass begun on this encoder is not ended yet (the encoder is
    /// "locked": WebGPU rejects any other command on it, Finish included). Tracked on WebGPU; false elsewhere.</summary>
    public virtual bool PassOpen => false;
    /// <summary>[malleus-perf] End every pass still open on this encoder (see <see cref="PassOpen"/>); returns how many.</summary>
    public virtual int EndOpenPasses() => 0;
}

/// <summary>A presentable surface (a window's swap chain). <see cref="Acquire"/> once per frame, render into the view,
/// <see cref="Present"/>. Its images are NOT GL-oriented: draw into them with <see cref="GpuPresenter"/> (which flips), or
/// with a pipeline that skips the clip-space flip.</summary>
public abstract class GpuSurface : GpuObject
{
    public GpuFormat Format
    {
        get; protected set;
    }
    public int Width
    {
        get; protected set;
    }
    public int Height
    {
        get; protected set;
    }
    public abstract void Configure(int width, int height, bool vsync);
    /// <summary>The current back buffer, or null when the surface is unavailable this frame (minimised, outdated).</summary>
    public abstract GpuTextureView? Acquire();
    public abstract void Present();

    /// <summary>[phase B] Present capture: allow <see cref="CapturePresent"/> (the swap chain gets copy-source usage; call
    /// before <see cref="Configure"/>, or it reconfigures). Returns false when the surface can't be read back.</summary>
    public virtual bool EnableCapture() => false;

    /// <summary>[phase B] Read back the image acquired this frame — exactly what <see cref="Present"/> hands to the OS: RGBA8,
    /// top row first, <see cref="Width"/> × <see cref="Height"/> surface pixels (retina size). Call after the frame's last
    /// Submit and before Present (blocks until the GPU is done). Null when capture is off or nothing was acquired.</summary>
    public virtual byte[]? CapturePresent() => null;

    /// <summary>[wave 2] Why the last <see cref="Acquire"/> returned what it did (backend status text), or null.</summary>
    public virtual string? LastAcquireStatus => null;
}

public abstract class GpuDevice : IDisposable
{
    public abstract GraphicsBackend Backend
    {
        get;
    }
    public abstract GpuCapabilities Caps
    {
        get;
    }

    public abstract GpuBuffer CreateBuffer(in BufferDesc desc);
    public abstract GpuTexture CreateTexture(in TextureDesc desc);
    public abstract GpuSampler CreateSampler(in SamplerDesc desc);
    public abstract GpuShaderModule CreateShaderModule(ShaderModuleDesc desc);
    public abstract GpuBindGroupLayout CreateBindGroupLayout(BindGroupLayoutDesc desc);
    public abstract GpuBindGroup CreateBindGroup(BindGroupDesc desc);
    public abstract GpuPipelineLayout CreatePipelineLayout(params GpuBindGroupLayout[] groups);
    public abstract GpuRenderPipeline CreateRenderPipeline(RenderPipelineDesc desc);
    public abstract GpuComputePipeline CreateComputePipeline(ComputePipelineDesc desc);
    public abstract GpuCommandEncoder CreateCommandEncoder(string? label = null);
    public abstract GpuRenderBundleEncoder CreateRenderBundleEncoder(RenderBundleEncoderDesc desc);

    // ── queue ──
    public abstract void WriteBuffer(GpuBuffer buffer, ulong offset, ReadOnlySpan<byte> data);
    public void WriteBuffer<T>(GpuBuffer buffer, ulong offset, ReadOnlySpan<T> data) where T : unmanaged
        => WriteBuffer(buffer, offset, MemoryMarshal.AsBytes(data));
    public void WriteBuffer<T>(GpuBuffer buffer, ulong offset, in T value) where T : unmanaged
        => WriteBuffer(buffer, offset, MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)));
    /// <summary>Upload one mip/layer region. Rows are tightly packed (<paramref name="bytesPerRow"/>), row 0 = bottom.</summary>
    public abstract void WriteTexture(GpuTexture texture, ReadOnlySpan<byte> data, int bytesPerRow, int x, int y, int width, int height, int mip = 0, int layer = 0);
    /// <summary>[wyrdmark-assets] Upload the same region of <paramref name="layers"/> consecutive array layers from
    /// <paramref name="layer"/> in one call: <paramref name="data"/> holds them back to back (each <paramref name="height"/> rows of
    /// <paramref name="bytesPerRow"/>). WebGPU: one queue.writeTexture (one staging allocation) instead of one per layer.</summary>
    public virtual void WriteTextureLayers(GpuTexture texture, ReadOnlySpan<byte> data, int bytesPerRow, int x, int y, int width, int height, int mip, int layer, int layers)
    {
        long image = (long)bytesPerRow * height;
        for (int l = 0; l < layers; l++)
            WriteTexture(texture, data.Slice((int)(image * l), (int)Math.Min(image, data.Length - image * l)), bytesPerRow, x, y, width, height, mip, layer + l);
    }
    /// <summary>[wyrdmark-assets] Wait until the submission made last has finished on the GPU (its staging memory freed).</summary>
    public virtual void WaitLastSubmission() => WaitIdle();
    public void WriteTexture(GpuTexture texture, ReadOnlySpan<byte> data, int mip = 0, int layer = 0)
    {
        int w = Math.Max(1, texture.Width >> mip), h = Math.Max(1, texture.Height >> mip);
        WriteTexture(texture, data, w * FormatInfo.BytesPerPixel(texture.Format), 0, 0, w, h, mip, layer);
    }
    public abstract void Submit(ReadOnlySpan<GpuCommandBuffer> commands);
    public void Submit(GpuCommandBuffer command) => Submit(new ReadOnlySpan<GpuCommandBuffer>(in command));

    /// <summary>Blocking readback of one mip level, tightly packed, GL row order (row 0 = bottom).</summary>
    public abstract byte[] ReadTexture(GpuTexture texture, int mip = 0, int layer = 0);
    /// <summary>[wave 3] <see cref="ReadTexture(GpuTexture, int, int)"/> into a caller's buffer (≥ width × height × bytes per
    /// pixel): no per-call allocation on WebGPU (a persistent staging buffer) — for per-frame readback (the live host).</summary>
    public virtual void ReadTexture(GpuTexture texture, Span<byte> destination, int mip = 0, int layer = 0) => ReadTexture(texture, mip, layer).CopyTo(destination);
    /// <summary>Blocking readback of a buffer range (the buffer needs CopySrc).</summary>
    public abstract byte[] ReadBuffer(GpuBuffer buffer, ulong offset, ulong size);
    /// <summary>Wait until the GPU has finished all submitted work.</summary>
    public abstract void WaitIdle();
    /// <summary>Bound the number of frames in flight: blocks until at most <paramref name="maxInFlight"/> submitted frames
    /// are unfinished. Call once per frame after the frame's last Submit.</summary>
    public abstract void EndFrame(int maxInFlight = 2);

    /// <summary>[wave 3] A set of <paramref name="count"/> timestamp slots, or null when the device has no timestamp queries.</summary>
    public virtual GpuQuerySet? CreateTimestampQuerySet(int count, string? label = null) => null;
    /// <summary>[wave 3] Nanoseconds per timestamp tick.</summary>
    public virtual double TimestampPeriodNs => 1.0;
    /// <summary>[wave 3] Start a non-blocking readback of a buffer range (copied after the work submitted so far; the source
    /// needs CopySrc), or null when the backend has none (GL: use <see cref="ReadBuffer"/>).</summary>
    public virtual GpuPendingRead? ReadBufferAsync(GpuBuffer buffer, ulong offset, ulong size) => null;
    /// <summary>[wave 3] A reusable non-blocking readback of up to <paramref name="capacity"/> bytes, or null (GL).</summary>
    public virtual GpuReadback? CreateReadback(ulong capacity, string? label = null) => null;
    /// <summary>[wyrdmark-perf-render] A mapped upload chunk of <paramref name="capacity"/> bytes (<see cref="GpuUploadChunk"/>), or null
    /// when the backend has none (GL).</summary>
    public virtual GpuUploadChunk? CreateUploadChunk(ulong capacity, string? label = null) => null;

    /// <summary>Validation / runtime errors reported by the backend since creation, and the last message.</summary>
    public int ErrorCount
    {
        get; protected set;
    }
    public string? LastError
    {
        get; protected set;
    }

    public abstract void Dispose();
}

public static class FormatInfo
{
    public static int BytesPerPixel(GpuFormat f) => f switch
    {
        GpuFormat.R8Unorm => 1,
        GpuFormat.RG8Unorm or GpuFormat.R16Float or GpuFormat.Depth16Unorm => 2,
        GpuFormat.Rgba8Unorm or GpuFormat.Rgba8UnormSrgb or GpuFormat.Bgra8Unorm or GpuFormat.Bgra8UnormSrgb or GpuFormat.RG16Float
            or GpuFormat.R32Float or GpuFormat.R32Uint or GpuFormat.R32Sint or GpuFormat.Rgb10A2Unorm or GpuFormat.RG11B10Ufloat
            or GpuFormat.Depth24Plus or GpuFormat.Depth24PlusStencil8 or GpuFormat.Depth32Float => 4,
        GpuFormat.Rgba16Float or GpuFormat.RG32Float => 8,
        GpuFormat.Rgba32Float or GpuFormat.Rgba32Uint => 16,
        _ => 4,
    };

    public static bool IsDepth(GpuFormat f) => f is GpuFormat.Depth16Unorm or GpuFormat.Depth24Plus or GpuFormat.Depth24PlusStencil8 or GpuFormat.Depth32Float;

    public static int VertexFormatSize(VertexFormat f) => f switch
    {
        VertexFormat.Float32 or VertexFormat.Uint32 or VertexFormat.Sint32 or VertexFormat.Unorm8x4 or VertexFormat.Uint8x4 => 4,
        VertexFormat.Snorm8x4 or VertexFormat.Unorm16x2 or VertexFormat.Snorm16x2 or VertexFormat.Float16x2 => 4,   // [malleus-perf]
        VertexFormat.Unorm16x4 or VertexFormat.Snorm16x4 or VertexFormat.Float16x4 => 8,                              // [malleus-perf]
        VertexFormat.Float32x2 or VertexFormat.Uint32x2 or VertexFormat.Sint32x2 => 8,
        VertexFormat.Float32x3 or VertexFormat.Uint32x3 or VertexFormat.Sint32x3 => 12,
        _ => 16,
    };
}

// (Per-thread CPU time: BdvEngine.ThreadCpu in BdvEngine.Core — this file's copy merged into it 2026-11-27.)

using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using BdvEngine.Rhi.Shaders;
using Silk.NET.OpenGL;

namespace BdvEngine;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
// [wyrdmark-post] Compute plumbing shared by the volumetric fog, GTAO, auto-exposure, LUT bake and TAA passes
// (docs/native/postfx2.md). A GLSL 450 (Vulkan flavour: separate texture* / sampler objects, set 0) compute shader compiled
// to SPIR-V with shaderc — the route ComputeKernel and VolumeBake take — over an explicit bind-group layout of textures,
// storage images, samplers and one std140 uniform block. Bind groups are cached by the GPU objects they hold, so a
// frame-graph texture that keeps its physical texture keeps its group (no allocation in the steady state).
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>[wyrdmark-post] One compute pipeline (GLSL 450 → SPIR-V) with its bind-group layout.</summary>
internal sealed class ComputeProgram : IDisposable
{
    public readonly string Name;
    private readonly string _src;
    private readonly BindGroupLayoutEntry[] _layout;
    private GpuComputePipeline? _pipe;
    private GpuBindGroupLayout? _bgl;
    private bool _failed;
    private readonly Dictionary<GroupKey, GpuBindGroup> _groups = new();

    /// <summary>Binding kinds of a <see cref="ComputeProgram"/> layout, in binding order.</summary>
    public ComputeProgram(string name, string glsl, params BindGroupLayoutEntry[] layout)
    {
        Name = name;
        _src = glsl;
        _layout = layout;
    }

    public static bool Supported => Gfx.Rhi is { } r && r.Device.Caps.Compute;
    public bool Ok => !_failed && Supported && Build();

    private bool Build()
    {
        if (_pipe != null)
            return true;
        if (_failed)
            return false;
        try
        {
            var d = Gfx.Rhi!.Device;
            var spv = ShadercCompiler.CompileToSpirv(_src, GlslStage.Compute, out var log, optimize: true)
                      ?? throw new InvalidOperationException("compile: " + log);
            _bgl = d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = _layout, Label = "post2." + Name });
            var m = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Spirv = spv, EntryPoint = "main", Label = "post2." + Name });
            _pipe = d.CreateComputePipeline(new ComputePipelineDesc { Layout = d.CreatePipelineLayout(_bgl), Module = m, Label = "post2." + Name });
            return true;
        }
        catch (Exception e)
        {
            _failed = true;
            Console.Error.WriteLine($"[post2] compute '{Name}' unavailable: {e.Message.Split('\n')[0]}");
            if (Environment.GetEnvironmentVariable("BDV_COMPUTE_VERBOSE") == "1")
                Console.Error.WriteLine(e.Message);
            return false;
        }
    }

    public GpuComputePipeline Pipeline => _pipe!;

    /// <summary>A bind group of these entries (cached by the objects they reference: up to 8 entries).</summary>
    public GpuBindGroup Group(ReadOnlySpan<BindGroupEntry> entries)
    {
        var key = new GroupKey(entries);
        if (_groups.TryGetValue(key, out var g))
            return g;
        if (_groups.Count > 64)
        {
            foreach (var o in _groups.Values)
                Gfx.Rhi!.Bury(o);
            _groups.Clear();
        }
        g = Gfx.Rhi!.Device.CreateBindGroup(new BindGroupDesc { Layout = _bgl!, Entries = entries.ToArray(), Label = "post2." + Name });
        _groups[key] = g;
        return g;
    }

    /// <summary>Forget cached groups (a texture they reference was destroyed).</summary>
    public void ForgetGroups()
    {
        if (Gfx.Rhi is { } r)
        foreach (var o in _groups.Values)
            r.Bury(o);
        _groups.Clear();
    }

    public void Dispose()
    {
        ForgetGroups();
        if (Gfx.Rhi is { } r)
        {
            if (_pipe != null)
                r.Bury(_pipe);
            if (_bgl != null)
                r.Bury(_bgl);
        }
        _pipe = null;
        _bgl = null;
    }

    private readonly struct GroupKey : IEquatable<GroupKey>
    {
        private readonly object? _a, _b, _c, _d, _e, _f, _g, _h, _i, _j, _k, _l;
        public GroupKey(ReadOnlySpan<BindGroupEntry> e)
        {
            static object? O(ReadOnlySpan<BindGroupEntry> e, int i) => i < e.Length ? (object?)e[i].View ?? (object?)e[i].Sampler ?? e[i].Buffer : null;
            _a = O(e, 0);
            _b = O(e, 1);
            _c = O(e, 2);
            _d = O(e, 3);
            _e = O(e, 4);
            _f = O(e, 5);
            _g = O(e, 6);
            _h = O(e, 7);
            _i = O(e, 8);
            _j = O(e, 9);
            _k = O(e, 10);
            _l = O(e, 11);
        }
        public bool Equals(GroupKey o) => ReferenceEquals(_a, o._a) && ReferenceEquals(_b, o._b) && ReferenceEquals(_c, o._c) && ReferenceEquals(_d, o._d)
            && ReferenceEquals(_e, o._e) && ReferenceEquals(_f, o._f) && ReferenceEquals(_g, o._g) && ReferenceEquals(_h, o._h)
            && ReferenceEquals(_i, o._i) && ReferenceEquals(_j, o._j) && ReferenceEquals(_k, o._k) && ReferenceEquals(_l, o._l);
        public override bool Equals(object? o) => o is GroupKey k && Equals(k);
        public override int GetHashCode() => HashCode.Combine(
            HashCode.Combine(RuntimeHelpers(_a), RuntimeHelpers(_b), RuntimeHelpers(_c), RuntimeHelpers(_d)),
            HashCode.Combine(RuntimeHelpers(_e), RuntimeHelpers(_f), RuntimeHelpers(_g), RuntimeHelpers(_h)),
            HashCode.Combine(RuntimeHelpers(_i), RuntimeHelpers(_j), RuntimeHelpers(_k), RuntimeHelpers(_l)));
        private static int RuntimeHelpers(object? o) => o == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
    }
}

/// <summary>[wyrdmark-post] A std140 uniform buffer for one compute dispatch family (re-uploaded per use; allocation-free).</summary>
internal sealed class ComputeUniforms<T> : IDisposable where T : unmanaged
{
    private GpuBuffer? _buf;
    private readonly string _label;
    public ComputeUniforms(string label)
    {
        _label = label;
    }
    public unsafe GpuBuffer Buffer => _buf ??= Gfx.Rhi!.Device.CreateBuffer(new BufferDesc((ulong)((sizeof(T) + 15) & ~15), BufferUsage.Uniform | BufferUsage.CopyDst, _label));
    public void Upload(in T value) => Gfx.Rhi!.Upload(Buffer, 0, MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)));
    public void Dispose()
    {
        if (_buf != null && Gfx.Rhi is { } r)
            r.Bury(_buf);
        _buf = null;
    }
}

/// <summary>[wyrdmark-post] Engine textures the post-2 passes create and the samplers they share.</summary>
internal static class PostTex
{
    /// <summary>A 3D texture (RGBA16F / R32F), linear-filtered and clamped, writable by compute on WebGPU.</summary>
    public static unsafe Texture Volume(string name, int w, int h, int d, bool rgba = true, bool smooth = true)
    {
        var t = Texture.Create3D(name, Math.Max(1, w), Math.Max(1, h), Math.Max(1, d), rgba ? TextureFormat.RGBA : TextureFormat.R,
                                 rgba ? TexelType.HalfFloat : TexelType.Float, null,
                                 new TextureOptions { Srgb = false, Smooth = smooth, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp, WrapT = TextureWrap.Clamp, WrapR = TextureWrap.Clamp },
                                 register: false);
        if (Gfx.Rhi is { } rhi && rhi.Device.Caps.Compute)
            rhi.AddStorageUsage(t.GlHandle);
        return t;
    }

    /// <summary>A 2D texture (RGBA16F / R32F / RGBA8), clamped, writable by compute on WebGPU.</summary>
    public static unsafe Texture Plane(string name, int w, int h, RgFormat f, bool smooth = true)
    {
        var gl = Gfx.Ctx;
        var (ifmt, pfmt, ptype) = RenderGraph.Formats(f);
        w = Math.Max(1, w);
        h = Math.Max(1, h);
        var t = Texture.CreateBlank("__post2_" + name, 1, 1);
        t.Bind();
        gl.TexImage2D(TextureTarget.Texture2D, 0, ifmt, (uint)w, (uint)h, 0, pfmt, ptype, (void*)0);
        t.SetStorage(w, h, f == RgFormat.Rgba8 ? TexelType.UnsignedByte : TexelType.HalfFloat);
        int fl = smooth ? (int)TextureMinFilter.Linear : (int)TextureMinFilter.Nearest;
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, fl);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, fl);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        gl.BindTexture(TextureTarget.Texture2D, 0);
        if (Gfx.Rhi is { } rhi && rhi.Device.Caps.Compute)
            rhi.AddStorageUsage(t.GlHandle);
        FullscreenPass.ForgetBindings();
        return t;
    }

    private static GpuSampler? _lin, _linRep, _point;
    public static GpuSampler LinearClamp => _lin ??= Gfx.Rhi!.Device.CreateSampler(new SamplerDesc
    {
        MinFilter = FilterMode.Linear,
        MagFilter = FilterMode.Linear,
        MipFilter = FilterMode.Nearest,
        AddressU = AddressMode.ClampToEdge,
        AddressV = AddressMode.ClampToEdge,
        AddressW = AddressMode.ClampToEdge,
        LodMin = 0,
        LodMax = 0,
        MaxAnisotropy = 1,
    });
    public static GpuSampler LinearRepeat => _linRep ??= Gfx.Rhi!.Device.CreateSampler(new SamplerDesc
    {
        MinFilter = FilterMode.Linear,
        MagFilter = FilterMode.Linear,
        MipFilter = FilterMode.Nearest,
        AddressU = AddressMode.Repeat,
        AddressV = AddressMode.Repeat,
        AddressW = AddressMode.Repeat,
        LodMin = 0,
        LodMax = 0,
        MaxAnisotropy = 1,
    });
    public static GpuSampler PointClamp => _point ??= Gfx.Rhi!.Device.CreateSampler(SamplerDesc.Nearest());

    // layout entry helpers
    public static BindGroupLayoutEntry Tex2D(int b, TextureSampleType t = TextureSampleType.Float) => BindGroupLayoutEntry.Texture(b, ShaderStage.Compute, t, TextureDimension.D2);
    public static BindGroupLayoutEntry Tex2DArray(int b, TextureSampleType t = TextureSampleType.Float) => BindGroupLayoutEntry.Texture(b, ShaderStage.Compute, t, TextureDimension.D2Array);
    public static BindGroupLayoutEntry Tex3D(int b, TextureSampleType t = TextureSampleType.Float) => BindGroupLayoutEntry.Texture(b, ShaderStage.Compute, t, TextureDimension.D3);
    public static BindGroupLayoutEntry Samp(int b, bool filtering = true) => BindGroupLayoutEntry.Sampler(b, ShaderStage.Compute, filtering ? SamplerBindingType.Filtering : SamplerBindingType.NonFiltering);
    public static BindGroupLayoutEntry Ubo(int b) => BindGroupLayoutEntry.Uniform(b, ShaderStage.Compute);
    public static BindGroupLayoutEntry Ssbo(int b, bool readOnly) => BindGroupLayoutEntry.Storage(b, ShaderStage.Compute, readOnly);
    public static BindGroupLayoutEntry Image(int b, GpuFormat f, TextureDimension dim) =>
        new()
        {
            Binding = b,
            Visibility = ShaderStage.Compute,
            Kind = BindingKind.StorageTexture,
            StorageFormat = f,
            ViewDimension = dim
        };
}

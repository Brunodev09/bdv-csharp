using System.Numerics;
using BdvEngine.Rhi.WebGpu.Native;

namespace BdvEngine.Rhi.WebGpu;

// [webgpu] The RHI objects on wgpu-native v29 (bindings: Native/WebGpu.g.cs + Native/Wgpu.Native.cs).

/// <summary>[malleus-perf2] <c>BDV_GPU_TALLY=1</c>: live GPU bytes by label (buffers, textures with their mips / samples), for
/// <c>GpuTally.Report()</c> — what the Metal allocation is made of (diagnostics; a dictionary update per create / release).</summary>
public static class GpuTally
{
    public static readonly bool On = Environment.GetEnvironmentVariable("BDV_GPU_TALLY") == "1";
    private static readonly Dictionary<string, (long Bytes, int N)> _by = new();
    internal static string Key(string? label)
    {
        if (string.IsNullOrEmpty(label))
            return "(unlabelled)";
        int cut = label.IndexOfAny(new[] { ':', '#', '[' });
        var k = cut > 0 ? label[..cut] : label;
        return k.Length > 48 ? k[..48] : k;
    }
    internal static void Add(string? label, long bytes, int n)
    {
        if (!On)
            return;
        var k = Key(label);
        lock (_by)
        {
            _by.TryGetValue(k, out var v);
            _by[k] = (v.Bytes + bytes, v.N + n);
            _total += bytes;
            _count += n;
        }
    }
    private static long _total, _count;
    /// <summary>Live bytes / objects the tally holds (0 when off).</summary>
    public static (long Bytes, long Count) Total
    {
        get
        {
            lock (_by)
                return (_total, _count);
        }
    }
    public static string Report(int top = 40)
    {
        lock (_by)
            return string.Join("\n", _by.Where(kv => kv.Value.Bytes > 0).OrderByDescending(kv => kv.Value.Bytes).Take(top).Select(kv => $"{kv.Value.Bytes / 1048576.0,8:F1} MB {kv.Value.N,5} {kv.Key}"))
            + $"\n   total {_by.Values.Sum(v => v.Bytes) / 1048576.0:F1} MB";
    }
    /// <summary>[malleus-memdiet] Live bytes / objects by label (a copy).</summary>
    public static List<(string Label, long Bytes, int N)> Snapshot()
    {
        lock (_by)
            return _by.Select(kv => (kv.Key, kv.Value.Bytes, kv.Value.N)).ToList();
    }
    internal static long TextureBytes(GpuFormat f, int w, int h, int layers, int mips, int samples, bool d3)
    {
        int bpp = f switch
        {
            GpuFormat.R8Unorm => 1,
            GpuFormat.RG8Unorm or GpuFormat.R16Float or GpuFormat.Depth16Unorm => 2,
            GpuFormat.Rgba16Float or GpuFormat.RG32Float => 8,
            GpuFormat.Rgba32Float => 16,
            _ => 4,
        };
        long b = 0;
        int ww = w, hh = h, dd = d3 ? layers : 1;
        for (int m = 0; m < mips; m++)
        {
            b += (long)ww * hh * dd * bpp;
            ww = Math.Max(1, ww / 2);
            hh = Math.Max(1, hh / 2);
            if (d3)
                dd = Math.Max(1, dd / 2);
        }
        return b * (d3 ? 1 : layers) * Math.Max(1, samples);
    }
}

/// <summary>[malleus-memdiet] <c>BDV_GPU_TALLY=1</c>: who made each GL-emulation texture / buffer (its label → the engine object's name
/// or the first caller outside the GL layer), so the tally reads by owner (<see cref="MemCensus"/>).</summary>
public static class GpuNames
{
    private static readonly Dictionary<string, string> _owner = new();
    public static void Note(string label, string owner)
    {
        lock (_owner)
            _owner[label] = owner;
    }
    public static string? Owner(string label)
    {
        lock (_owner)
            return _owner.TryGetValue(label, out var o) ? o : null;
    }
    /// <summary>[mal1211-verse] <c>BDV_GPU_TALLY=1</c>: a texture destroyed on the GPU — its label, its maker, the thread and the
    /// first frames outside the GL / RHI layer (a wgpu "Texture with 'gltexN' label has been destroyed" panic then names it).</summary>
    public static void Destroyed(string? label)
    {
        var st = new System.Diagnostics.StackTrace(1, false);
        var sb = new System.Text.StringBuilder();
        int kept = 0;
        for (int i = 0; i < st.FrameCount && kept < 3; i++)
        {
            var m = st.GetFrame(i)?.GetMethod();
            var t = m?.DeclaringType;
            if (t == null)
                continue;
            string n = t.FullName ?? t.Name;
            if (n.StartsWith("BdvEngine.Rhi.WebGpu") || n.StartsWith("System."))
                continue;
            sb.Append(kept++ == 0 ? "" : " < ").Append(n).Append('.').Append(m!.Name);
        }
        Console.Error.WriteLine($"[gpu-tally] destroy {label ?? "?"} (made by {(label != null ? Owner(label) : null) ?? "?"}) thread {Environment.CurrentManagedThreadId} <- {sb}");
    }
    private static readonly HashSet<string> _staleSeen = new();
    /// <summary>[mal1211-verse] <c>BDV_GPU_TALLY=1</c>: a destroyed texture about to be recorded (a bind group set, a pass attachment,
    /// a copy) — the submit would fail with "has been destroyed"; logged once per texture and site, with the callers.</summary>
    public static void CheckLive(GpuTexture? t, string site)
    {
        if (t == null || !t.IsDisposed)
            return;
        string key = (t.Label ?? "?") + "|" + site;
        lock (_staleSeen)
            if (!_staleSeen.Add(key))
                return;
        var st = new System.Diagnostics.StackTrace(1, false);
        var sb = new System.Text.StringBuilder();
        int kept = 0;
        for (int i = 0; i < st.FrameCount && kept < 10; i++)
        {
            var m = st.GetFrame(i)?.GetMethod();
            var ty = m?.DeclaringType;
            if (ty == null)
                continue;
            string n = ty.FullName ?? ty.Name;
            if (n.StartsWith("BdvEngine.Rhi.WebGpu") || n.StartsWith("System."))
                continue;
            sb.Append(kept++ == 0 ? "" : " < ").Append(n).Append('.').Append(m!.Name);
        }
        Console.Error.WriteLine($"[gpu-tally] STALE {t.Label ?? "?"} (made by {(t.Label != null ? Owner(t.Label) : null) ?? "?"}) used by {site} after its destroy <- {sb}");
    }
    /// <summary>Note the first stack frame outside the GL / RHI layer and the engine's generic mesh / texture code.</summary>
    public static void NoteCaller(string label)
    {
        var st = new System.Diagnostics.StackTrace(1, false);
        string where = "?";
        for (int i = 0; i < st.FrameCount; i++)
        {
            var t = st.GetFrame(i)?.GetMethod()?.DeclaringType;
            if (t == null)
                continue;
            string n = t.FullName ?? t.Name;
            if (n.StartsWith("BdvEngine.Rhi") || n.StartsWith("BdvEngine.Gl") || n == "BdvEngine.GfxContext" || n.StartsWith("System."))
                continue;
            where = n + "." + st.GetFrame(i)!.GetMethod()!.Name;
            break;
        }
        Note(label, where);
    }
}

public sealed unsafe class WgpuBuffer : GpuBuffer
{
    private readonly WgpuDevice _d;
    internal WGPUBuffer Handle;

    internal WgpuBuffer(WgpuDevice d, in BufferDesc desc, bool mappedAtCreation = false)   // [wyrdmark-perf-render] mappedAtCreation (upload chunks)
    {
        _d = d;
        Size = (desc.Size + 3) & ~3UL;
        Usage = desc.Usage;
        Label = desc.Label;
        using var s = new Utf8Scratch();
        var bd = new WGPUBufferDescriptor { Label = s.View(desc.Label), Size = Size, Usage = WgpuDevice.BufUsage(desc.Usage), MappedAtCreation = mappedAtCreation };
        Handle = Wgpu.DeviceCreateBuffer(d.Device, &bd);
        if (Handle.IsNull)
            throw new GpuValidationException($"buffer '{desc.Label}' ({desc.Size} B) could not be created");
        GpuTally.Add(Label, (long)Size, 1);   // [malleus-perf2]
    }

    protected override void Release()
    {
        if (Handle.IsNull)
            return;
        GpuTally.Add(Label, -(long)Size, -1);   // [malleus-perf2]
        Wgpu.BufferDestroy(Handle);
        Wgpu.BufferRelease(Handle);
        Handle = default;
    }
}

public sealed unsafe class WgpuTexture : GpuTexture
{
    private readonly WgpuDevice _d;
    internal WGPUTexture Handle;
    private readonly bool _owned;
    private WgpuTextureView? _view;

    private WgpuTexture(WgpuDevice d, WGPUTexture h, bool owned)
    {
        _d = d;
        Handle = h;
        _owned = owned;
    }

    internal WgpuTexture(WgpuDevice d, in TextureDesc desc)
    {
        _d = d;
        _owned = true;
        Width = desc.Width;
        Height = desc.Height;
        DepthOrLayers = Math.Max(1, desc.Dimension == TextureDimension.Cube ? 6 : desc.DepthOrLayers);
        MipLevels = Math.Max(1, desc.MipLevels);
        Format = desc.Format;
        Usage = desc.Usage;
        Dimension = desc.Dimension;
        Label = desc.Label;
        SampleCount = Math.Max(1, desc.SampleCount);   // [wave 3]
        using var s = new Utf8Scratch();
        var td = new WGPUTextureDescriptor
        {
            Label = s.View(desc.Label),
            Usage = WgpuDevice.TexUsage(desc.Usage),
            Dimension = desc.Dimension == TextureDimension.D3 ? WGPUTextureDimension._3D : WGPUTextureDimension._2D,
            Size = new WGPUExtent3D { Width = (uint)Width, Height = (uint)Height, DepthOrArrayLayers = (uint)DepthOrLayers },
            Format = WgpuDevice.Fmt(desc.Format),
            MipLevelCount = (uint)MipLevels,
            SampleCount = (uint)Math.Max(1, desc.SampleCount),
        };
        Handle = Wgpu.DeviceCreateTexture(d.Device, &td);
        if (Handle.IsNull)
            throw new GpuValidationException($"texture '{desc.Label}' could not be created");
        if (GpuTally.On)
        {
            _tallyBytes = GpuTally.TextureBytes(Format, Width, Height, DepthOrLayers, MipLevels, SampleCount, desc.Dimension == TextureDimension.D3);
            GpuTally.Add(Label, _tallyBytes, 1);
        }   // [malleus-perf2]
    }
    private long _tallyBytes;

    /// <summary>Wrap a texture wgpu owns (a surface image).</summary>
    internal static WgpuTexture Wrap(WgpuDevice d, WGPUTexture h, int w, int hgt, GpuFormat f)
        => new(d, h, owned: false)
        {
            Width = w,
            Height = hgt,
            DepthOrLayers = 1,
            MipLevels = 1,
            Format = f,
            Usage = TextureUsage.RenderTarget,
            Dimension = TextureDimension.D2
        };

    public override GpuTextureView View => _view ??= new WgpuTextureView(_d, this, Dimension, 0, MipLevels, 0, DepthOrLayers);

    public override GpuTextureView CreateView(TextureDimension dim, int baseMip = 0, int mipCount = 1, int baseLayer = 0, int layerCount = 1)
        => _d.Track(new WgpuTextureView(_d, this, dim, baseMip, mipCount, baseLayer, layerCount));

    protected override void Release()
    {
        _view?.Dispose();
        if (Handle.IsNull)
            return;
        if (_tallyBytes != 0)
        {
            GpuTally.Add(Label, -_tallyBytes, -1);
            _tallyBytes = 0;
        }   // [malleus-perf2]
        if (_owned)
        {
            if (GpuTally.On)
                GpuNames.Destroyed(Label);   // [mal1211-verse] (BDV_GPU_TALLY: which texture a "has been destroyed" names)
            Wgpu.TextureDestroy(Handle);
            Wgpu.TextureRelease(Handle);
        }
        Handle = default;
    }
}

public sealed unsafe class WgpuTextureView : GpuTextureView
{
    private readonly WgpuDevice _d;
    internal WGPUTextureView Handle;

    internal WgpuTextureView(WgpuDevice d, WgpuTexture t, TextureDimension dim, int baseMip, int mipCount, int baseLayer, int layerCount)
    {
        _d = d;
        Texture = t;
        BaseMip = baseMip;
        BaseLayer = baseLayer;
        var vd = new WGPUTextureViewDescriptor
        {
            Label = WGPUStringView.Null,
            Format = WgpuDevice.Fmt(t.Format),
            Dimension = WgpuDevice.ViewDim(dim),
            BaseMipLevel = (uint)baseMip,
            MipLevelCount = (uint)mipCount,
            BaseArrayLayer = (uint)baseLayer,
            ArrayLayerCount = (uint)(dim == TextureDimension.D3 ? 1 : layerCount),
            Aspect = WGPUTextureAspect.All,
            Usage = WGPUTextureUsage.None,   // = the texture's usage
        };
        Handle = Wgpu.TextureCreateView(t.Handle, &vd);
    }

    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.TextureViewRelease(Handle);
            Handle = default;
        }
    }
}

public sealed unsafe class WgpuSampler : GpuSampler
{
    private readonly WgpuDevice _d;
    internal WGPUSampler Handle;

    internal WgpuSampler(WgpuDevice d, in SamplerDesc s)
    {
        _d = d;
        Desc = s;
        static WGPUAddressMode A(AddressMode a) => a switch
        {
            AddressMode.ClampToEdge => WGPUAddressMode.ClampToEdge,
            AddressMode.MirrorRepeat => WGPUAddressMode.MirrorRepeat,
            _ => WGPUAddressMode.Repeat
        };
        static WGPUFilterMode F(FilterMode f) => f == FilterMode.Linear ? WGPUFilterMode.Linear : WGPUFilterMode.Nearest;
        bool allLinear = s.MinFilter == FilterMode.Linear && s.MagFilter == FilterMode.Linear && s.MipFilter == FilterMode.Linear;
        var sd = new WGPUSamplerDescriptor
        {
            Label = WGPUStringView.Null,
            AddressModeU = A(s.AddressU),
            AddressModeV = A(s.AddressV),
            AddressModeW = A(s.AddressW),
            MinFilter = F(s.MinFilter),
            MagFilter = F(s.MagFilter),
            MipmapFilter = s.MipFilter == FilterMode.Linear ? WGPUMipmapFilterMode.Linear : WGPUMipmapFilterMode.Nearest,
            LodMinClamp = s.LodMin,
            LodMaxClamp = s.LodMax <= 0 && s.LodMin <= 0 ? 32 : s.LodMax,
            Compare = s.Compare is { } c ? WgpuDevice.Cmp(c) : WGPUCompareFunction.Undefined,
            MaxAnisotropy = (ushort)(allLinear ? Math.Clamp(s.MaxAnisotropy, 1, 16) : 1),
        };
        Handle = Wgpu.DeviceCreateSampler(d.Device, &sd);
    }

    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.SamplerRelease(Handle);
            Handle = default;
        }
    }
}

public sealed unsafe class WgpuShaderModule : GpuShaderModule
{
    private readonly WgpuDevice _d;
    internal WGPUShaderModule Handle;
    internal readonly string EntryPoint;

    /// <summary>[malleus-perf2] <c>BDV_SHADER_SALT=&lt;text&gt;</c> (diagnostics): every WGSL entry point gets the suffix, so the
    /// Metal source the driver sees is new and the system's Metal compiler cache misses — the cost of a first launch ever (or the
    /// first run after a shader change), measured without deleting any system cache.</summary>
    private static readonly string? Salt = Environment.GetEnvironmentVariable("BDV_SHADER_SALT") is { Length: > 0 } v ? "_" + System.Text.RegularExpressions.Regex.Replace(v, "[^A-Za-z0-9]", "") : null;

    // the SPIR-V variant: the entry point "main" (4 bytes + a null word: OpEntryPoint's literal and OpName's) becomes another
    // 4-letter name derived from the salt — same word count, so the module stays valid
    private static readonly string SpirvSaltName = Salt == null ? "main" : "m" + ((uint)Salt.GetHashCode() % 46656).ToString("x3").PadLeft(3, 'z')[..3];
    private static byte[]? SaltSpirv(byte[] code)
    {
        var a = (byte[])code.Clone();
        bool any = false;
        var name = System.Text.Encoding.ASCII.GetBytes(SpirvSaltName);
        for (int i = 20; i + 8 <= a.Length; i += 4)
            if (a[i] == (byte)'m' && a[i + 1] == (byte)'a' && a[i + 2] == (byte)'i' && a[i + 3] == (byte)'n' && a[i + 4] == 0 && a[i + 5] == 0 && a[i + 6] == 0 && a[i + 7] == 0)
            {
                name.CopyTo(a, i);
                any = true;
            }
        return any ? a : null;
    }

    internal WgpuShaderModule(WgpuDevice d, ShaderModuleDesc desc)
    {
        _d = d;
        Stage = desc.Stage;
        Label = desc.Label;
        EntryPoint = desc.EntryPoint;
        string? wgsl = desc.Wgsl;
        byte[]? spirv = desc.Spirv;
        if (Salt != null && wgsl != null && !string.IsNullOrEmpty(desc.EntryPoint))
        {
            wgsl = System.Text.RegularExpressions.Regex.Replace(wgsl, @"\bfn\s+" + System.Text.RegularExpressions.Regex.Escape(desc.EntryPoint) + @"\s*\(", "fn " + desc.EntryPoint + Salt + "(");
            EntryPoint = desc.EntryPoint + Salt;
        }
        else if (Salt != null && spirv != null && (desc.EntryPoint ?? "main") == "main" && SaltSpirv(spirv) is { } salted)
        {
            spirv = salted;
            EntryPoint = SpirvSaltName;
        }
        Handle = new WGPUShaderModule(d.Checked($"shader module '{desc.Label}'", () =>
        {
            using var s = new Utf8Scratch();
            if (wgsl != null)
            {
                var wd = new WGPUShaderSourceWGSL { Chain = new WGPUChainedStruct { SType = WGPUSType.ShaderSourceWGSL }, Code = s.View(wgsl) };
                var md = new WGPUShaderModuleDescriptor { NextInChain = &wd.Chain, Label = s.View(desc.Label) };
                return Create(d, &md);
            }
            if (spirv != null)
            {
                fixed (byte* p = spirv)
                {
                    var sd = new WGPUShaderSourceSPIRV { Chain = new WGPUChainedStruct { SType = WGPUSType.ShaderSourceSPIRV }, CodeSize = (uint)(spirv.Length / 4), Code = (uint*)p };
                    var md = new WGPUShaderModuleDescriptor { NextInChain = &sd.Chain, Label = s.View(desc.Label) };
                    return Create(d, &md);
                }
            }
            throw new ArgumentException($"shader '{desc.Label}': the WebGPU backend needs WGSL or SPIR-V");
        }));
    }

    /// <summary>[wave 3] A module with the device's naga runtime checks (<see cref="WgpuDevice.ShaderRuntimeChecks"/>): the plain
    /// <c>wgpuDeviceCreateShaderModule</c> = bounds checks + forced loop bounding; the latter adds a counter to every loop,
    /// which keeps Metal from unrolling / optimising loop-heavy shaders.</summary>
    private static nint Create(WgpuDevice d, WGPUShaderModuleDescriptor* md)
    {
        ulong checks = d.ShaderRuntimeChecks;
        if (checks == (WGPUShaderRuntimeChecks.BoundsChecks | WGPUShaderRuntimeChecks.ForceLoopBounding) || Wgpu.DeviceCreateShaderModuleTrusted == null)
            return Wgpu.DeviceCreateShaderModule(d.Device, md).Handle;
        return Wgpu.DeviceCreateShaderModuleTrusted(d.Device, md, checks).Handle;
    }

    /// <summary>GLSL 450 through naga's GLSL front end (wgpu.h WGPUShaderSourceGLSL).</summary>
    internal WgpuShaderModule(WgpuDevice d, ShaderStage stage, string glsl, string? label)
    {
        _d = d;
        Stage = stage;
        Label = label;
        EntryPoint = "main";
        Handle = new WGPUShaderModule(d.Checked($"shader module '{label}' (naga GLSL)", () =>
        {
            using var s = new Utf8Scratch();
            var gd = new WGPUShaderSourceGLSL { Chain = new WGPUChainedStruct { SType = WGPUNativeSType.ShaderSourceGLSL }, Stage = WgpuDevice.Stages(stage), Code = s.View(glsl) };
            var md = new WGPUShaderModuleDescriptor { NextInChain = &gd.Chain, Label = s.View(label) };
            return Create(d, &md);   // [perf-gpu] the device's naga runtime checks, like the SPIR-V modules (no forced loop bounding)
        }));
    }

    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.ShaderModuleRelease(Handle);
            Handle = default;
        }
    }
}

public sealed unsafe class WgpuBindGroupLayout : GpuBindGroupLayout
{
    private readonly WgpuDevice _d;
    internal WGPUBindGroupLayout Handle;

    internal WgpuBindGroupLayout(WgpuDevice d, BindGroupLayoutDesc desc)
    {
        _d = d;
        Entries = desc.Entries;
        Label = desc.Label;
        int n = desc.Entries.Length;
        var e = new WGPUBindGroupLayoutEntry[Math.Max(1, n)];   // zero = BindingNotUsed for the unused members
        for (int i = 0; i < n; i++)
        {
            var s = desc.Entries[i];
            e[i].Binding = (uint)s.Binding;
            e[i].Visibility = WgpuDevice.Stages(s.Visibility);
            switch (s.Kind)
            {
                case BindingKind.UniformBuffer:
                case BindingKind.StorageBuffer:
                case BindingKind.ReadOnlyStorageBuffer:
                    e[i].Buffer = new WGPUBufferBindingLayout
                    {
                        Type = s.Kind switch { BindingKind.UniformBuffer => WGPUBufferBindingType.Uniform, BindingKind.StorageBuffer => WGPUBufferBindingType.Storage, _ => WGPUBufferBindingType.ReadOnlyStorage },
                        HasDynamicOffset = s.HasDynamicOffset,
                        MinBindingSize = s.MinBindingSize,
                    };
                    break;
                case BindingKind.Texture:
                    e[i].Texture = new WGPUTextureBindingLayout
                    {
                        SampleType = s.SampleType switch
                        {
                            TextureSampleType.UnfilterableFloat => WGPUTextureSampleType.UnfilterableFloat,
                            TextureSampleType.Depth => WGPUTextureSampleType.Depth,
                            TextureSampleType.Sint => WGPUTextureSampleType.Sint,
                            TextureSampleType.Uint => WGPUTextureSampleType.Uint,
                            _ => WGPUTextureSampleType.Float,
                        },
                        ViewDimension = WgpuDevice.ViewDim(s.ViewDimension),
                        Multisampled = s.Multisampled,
                    };
                    break;
                case BindingKind.Sampler:
                    e[i].Sampler = new WGPUSamplerBindingLayout
                    {
                        Type = s.SamplerType switch { SamplerBindingType.NonFiltering => WGPUSamplerBindingType.NonFiltering, SamplerBindingType.Comparison => WGPUSamplerBindingType.Comparison, _ => WGPUSamplerBindingType.Filtering },
                    };
                    break;
                case BindingKind.StorageTexture:
                    e[i].StorageTexture = new WGPUStorageTextureBindingLayout
                    {
                        Access = WGPUStorageTextureAccess.WriteOnly,
                        Format = WgpuDevice.Fmt(s.StorageFormat),
                        ViewDimension = WgpuDevice.ViewDim(s.ViewDimension),
                    };
                    break;
            }
        }
        Handle = new WGPUBindGroupLayout(d.Checked($"bind group layout '{desc.Label}'", () =>
        {
            fixed (WGPUBindGroupLayoutEntry* ep = e)
            {
                var bd = new WGPUBindGroupLayoutDescriptor { Label = WGPUStringView.Null, EntryCount = (nuint)n, Entries = ep };
                return Wgpu.DeviceCreateBindGroupLayout(d.Device, &bd).Handle;
            }
        }));
    }

    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.BindGroupLayoutRelease(Handle);
            Handle = default;
        }
    }
}

public sealed unsafe class WgpuBindGroup : GpuBindGroup
{
    private readonly WgpuDevice _d;
    internal WGPUBindGroup Handle;
    internal GpuTextureView[]? TallyViews;   // [mal1211-verse] (BDV_GPU_TALLY)
    internal void TallyCheck(string site)
    {
        if (TallyViews != null)
            foreach (var v in TallyViews)
                GpuNames.CheckLive(v.Texture, $"{site} '{Label}'");
    }

    internal WgpuBindGroup(WgpuDevice d, BindGroupDesc desc)
    {
        _d = d;
        Layout = desc.Layout;
        Label = desc.Label;
        int n = desc.Entries.Length;
        var e = new WGPUBindGroupEntry[Math.Max(1, n)];
        for (int i = 0; i < n; i++)
        {
            var s = desc.Entries[i];
            e[i].Binding = (uint)s.Binding;
            if (s.Buffer != null)
            {
                e[i].Buffer = ((WgpuBuffer)s.Buffer).Handle;
                e[i].Offset = s.Offset;
                e[i].Size = s.Size == 0 ? s.Buffer.Size - s.Offset : s.Size;
            }
            if (s.View != null)
                e[i].TextureView = ((WgpuTextureView)s.View).Handle;
            if (s.Sampler != null)
                e[i].Sampler = ((WgpuSampler)s.Sampler).Handle;
        }
        if (GpuTally.On)   // [mal1211-verse] (BDV_GPU_TALLY) the views it holds, checked when it is set
        {
            var vs = new List<GpuTextureView>();
            foreach (var en in desc.Entries)
                if (en.View != null)
                {
                    vs.Add(en.View);
                    GpuNames.CheckLive(en.View.Texture, $"bind group '{desc.Label}' (made)");
                }
            TallyViews = vs.ToArray();
        }
        var layout = ((WgpuBindGroupLayout)desc.Layout).Handle;
        Handle = new WGPUBindGroup(d.Checked($"bind group '{desc.Label}'", () =>
        {
            fixed (WGPUBindGroupEntry* ep = e)
            {
                var bd = new WGPUBindGroupDescriptor { Label = WGPUStringView.Null, Layout = layout, EntryCount = (nuint)n, Entries = ep };
                return Wgpu.DeviceCreateBindGroup(d.Device, &bd).Handle;
            }
        }));
    }

    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.BindGroupRelease(Handle);
            Handle = default;
        }
    }
}

public sealed unsafe class WgpuPipelineLayout : GpuPipelineLayout
{
    private readonly WgpuDevice _d;
    internal WGPUPipelineLayout Handle;

    internal WgpuPipelineLayout(WgpuDevice d, GpuBindGroupLayout[] groups, int immediateSize = 0)
    {
        _d = d;
        Groups = groups;
        var p = stackalloc WGPUBindGroupLayout[Math.Max(1, groups.Length)];
        for (int i = 0; i < groups.Length; i++)
            p[i] = ((WgpuBindGroupLayout)groups[i]).Handle;
        var pd = new WGPUPipelineLayoutDescriptor { Label = WGPUStringView.Null, BindGroupLayoutCount = (nuint)groups.Length, BindGroupLayouts = p, ImmediateSize = (uint)immediateSize };
        Handle = Wgpu.DeviceCreatePipelineLayout(d.Device, &pd);
    }

    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.PipelineLayoutRelease(Handle);
            Handle = default;
        }
    }
}

public sealed unsafe class WgpuRenderPipeline : GpuRenderPipeline
{
    private readonly WgpuDevice _d;
    internal WGPURenderPipeline Handle;

    internal WgpuRenderPipeline(WgpuDevice d, RenderPipelineDesc desc)
    {
        _d = d;
        Layout = desc.Layout;
        Label = desc.Label;
        Handle = new WGPURenderPipeline(d.Checked($"render pipeline '{desc.Label}'", () => Create(d, desc)));
    }

    private static nint Create(WgpuDevice d, RenderPipelineDesc desc)
    {
        using var s = new Utf8Scratch();
        int nb = desc.VertexBuffers.Length;
        int na = 0;
        foreach (var vb in desc.VertexBuffers)
            na += vb.Attributes.Length;
        var buffers = stackalloc WGPUVertexBufferLayout[Math.Max(1, nb)];
        var attrs = stackalloc WGPUVertexAttribute[Math.Max(1, na)];
        int ai = 0;
        for (int i = 0; i < nb; i++)
        {
            var vb = desc.VertexBuffers[i];
            var first = attrs + ai;
            foreach (var a in vb.Attributes)
                attrs[ai++] = new WGPUVertexAttribute { Format = WgpuDevice.VFmt(a.Format), Offset = (ulong)a.Offset, ShaderLocation = (uint)a.Location };
            buffers[i] = new WGPUVertexBufferLayout
            {
                ArrayStride = (ulong)vb.Stride,
                StepMode = vb.StepMode == VertexStepMode.Instance || vb.Stride == 0 ? WGPUVertexStepMode.Instance : WGPUVertexStepMode.Vertex,
                AttributeCount = (nuint)vb.Attributes.Length,
                Attributes = first,
            };
        }
        var vs = (WgpuShaderModule)desc.Vertex;
        var rd = new WGPURenderPipelineDescriptor
        {
            Label = s.View(desc.Label),
            Layout = desc.Layout is WgpuPipelineLayout pl ? pl.Handle : default,   // null = WebGPU's "auto" layout
            Vertex = new WGPUVertexState { Module = vs.Handle, EntryPoint = s.View(vs.EntryPoint), BufferCount = (nuint)nb, Buffers = buffers },
            Primitive = new WGPUPrimitiveState
            {
                Topology = desc.Topology switch
                {
                    PrimitiveTopology.TriangleStrip => WGPUPrimitiveTopology.TriangleStrip,
                    PrimitiveTopology.LineList => WGPUPrimitiveTopology.LineList,
                    PrimitiveTopology.LineStrip => WGPUPrimitiveTopology.LineStrip,
                    PrimitiveTopology.PointList => WGPUPrimitiveTopology.PointList,
                    _ => WGPUPrimitiveTopology.TriangleList,
                },
                // [wave 2] indexed strips must name their index format (and only strips may)
                StripIndexFormat = desc.Topology is PrimitiveTopology.TriangleStrip or PrimitiveTopology.LineStrip && desc.StripIndexFormat is { } sif
                    ? (sif == IndexFormat.Uint32 ? WGPUIndexFormat.Uint32 : WGPUIndexFormat.Uint16) : WGPUIndexFormat.Undefined,
                // The GL-in-memory convention flips clip-space y, which reverses screen-space winding.
                FrontFace = desc.FrontFace == FrontFace.Ccw ? WGPUFrontFace.CW : WGPUFrontFace.CCW,
                CullMode = desc.Cull switch { CullMode.Front => WGPUCullMode.Front, CullMode.Back => WGPUCullMode.Back, _ => WGPUCullMode.None },
            },
            Multisample = new WGPUMultisampleState { Count = (uint)Math.Max(1, desc.SampleCount), Mask = ~0u, AlphaToCoverageEnabled = desc.AlphaToCoverage && desc.SampleCount > 1 },
        };
        // [wave 3] wireframe: wgpu-native's PrimitiveStateExtras (feature PolygonModeLine)
        WGPUPrimitiveStateExtras pex;
        if (desc.PolygonMode == GpuPolygonMode.Line && d.Caps.PolygonModeLine)
        {
            pex = new WGPUPrimitiveStateExtras { Chain = new WGPUChainedStruct { SType = WGPUNativeSType.PrimitiveStateExtras }, PolygonMode = 1 };
            rd.Primitive.NextInChain = &pex.Chain;
        }
        WGPUDepthStencilState ds;
        if (desc.DepthStencil is { } dss)
        {
            var keep = new WGPUStencilFaceState { Compare = WGPUCompareFunction.Always, FailOp = WGPUStencilOperation.Keep, DepthFailOp = WGPUStencilOperation.Keep, PassOp = WGPUStencilOperation.Keep };
            // [wave 3] the stencil test, on formats that have a stencil aspect
            bool stencil = dss.StencilEnabled && dss.Format is GpuFormat.Depth24PlusStencil8;
            ds = new WGPUDepthStencilState
            {
                Format = WgpuDevice.Fmt(dss.Format),
                DepthWriteEnabled = dss.DepthWrite ? WGPUOptionalBool.True : WGPUOptionalBool.False,
                DepthCompare = WgpuDevice.Cmp(dss.DepthCompare),
                StencilFront = stencil ? WgpuDevice.Face(dss.StencilFront) : keep,
                StencilBack = stencil ? WgpuDevice.Face(dss.StencilBack) : keep,
                StencilReadMask = stencil ? dss.StencilReadMask & 0xFF : 0xFF,
                StencilWriteMask = stencil ? dss.StencilWriteMask & 0xFF : 0,
                DepthBias = dss.DepthBias,
                DepthBiasSlopeScale = dss.DepthBiasSlopeScale,
                DepthBiasClamp = dss.DepthBiasClamp,
            };
            rd.DepthStencil = &ds;
        }
        int nt = desc.ColorTargets.Length;
        var targets = stackalloc WGPUColorTargetState[Math.Max(1, nt)];
        var blends = stackalloc WGPUBlendState[Math.Max(1, nt)];
        for (int i = 0; i < nt; i++)
        {
            var t = desc.ColorTargets[i];
            targets[i] = new WGPUColorTargetState
            {
                Format = WgpuDevice.Fmt(t.Format),
                WriteMask = (WGPUColorWriteMask)(t.WriteMask == 0 ? 0xF : t.WriteMask & 0xF),   // bit 0x10: exact mask (0x10 alone = no colour writes)
            };
            if (t.Blend is { } b)
            {
                blends[i] = new WGPUBlendState
                {
                    Color = new WGPUBlendComponent { SrcFactor = WgpuDevice.Bf(b.Color.Src), DstFactor = WgpuDevice.Bf(b.Color.Dst), Operation = WgpuDevice.Bo(b.Color.Op) },
                    Alpha = new WGPUBlendComponent { SrcFactor = WgpuDevice.Bf(b.Alpha.Src), DstFactor = WgpuDevice.Bf(b.Alpha.Dst), Operation = WgpuDevice.Bo(b.Alpha.Op) },
                };
                targets[i].Blend = &blends[i];
            }
        }
        WGPUFragmentState fs;
        if (desc.Fragment is WgpuShaderModule fm)
        {
            fs = new WGPUFragmentState { Module = fm.Handle, EntryPoint = s.View(fm.EntryPoint), TargetCount = (nuint)nt, Targets = targets };
            rd.Fragment = &fs;
        }
        return Wgpu.DeviceCreateRenderPipeline(d.Device, &rd).Handle;
    }

    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.RenderPipelineRelease(Handle);
            Handle = default;
        }
    }
}

/// <summary>[wave 3] A timestamp query set.</summary>
public sealed unsafe class WgpuQuerySet : GpuQuerySet
{
    internal WGPUQuerySet Handle;
    internal WgpuQuerySet(WgpuDevice d, int count, string? label)
    {
        Count = count;
        Label = label;
        using var s = new Utf8Scratch();
        var qd = new WGPUQuerySetDescriptor { Label = s.View(label), Type = WGPUQueryType.Timestamp, Count = (uint)count };
        Handle = Wgpu.DeviceCreateQuerySet(d.Device, &qd);
        if (Handle.IsNull)
            throw new GpuValidationException($"query set '{label}' could not be created");
    }
    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.QuerySetRelease(Handle);
            Handle = default;
        }   // (wgpu-native v29: Destroy drops the registry entry too, a Release after it panics "Cannot remove a vacant resource")
    }
}

public sealed unsafe class WgpuComputePipeline : GpuComputePipeline
{
    private readonly WgpuDevice _d;
    internal WGPUComputePipeline Handle;

    internal WgpuComputePipeline(WgpuDevice d, ComputePipelineDesc desc)
    {
        _d = d;
        Layout = desc.Layout;
        Label = desc.Label;
        Handle = new WGPUComputePipeline(d.Checked($"compute pipeline '{desc.Label}'", () =>
        {
            using var s = new Utf8Scratch();
            var m = (WgpuShaderModule)desc.Module;
            var cd = new WGPUComputePipelineDescriptor
            {
                Label = s.View(desc.Label),
                Layout = ((WgpuPipelineLayout)desc.Layout).Handle,
                Compute = new WGPUComputeState { Module = m.Handle, EntryPoint = s.View(m.EntryPoint) },
            };
            return Wgpu.DeviceCreateComputePipeline(d.Device, &cd).Handle;
        }));
    }

    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.ComputePipelineRelease(Handle);
            Handle = default;
        }
    }
}

// ── commands ─────────────────────────────────────────────────────────────────────────────────────────────────────

public sealed unsafe class WgpuCommandBuffer : GpuCommandBuffer
{
    private WGPUCommandBuffer _handle;
    internal WgpuCommandBuffer(WGPUCommandBuffer h)
    {
        _handle = h;
    }
    /// <summary>Hand the native buffer to Submit (which releases it).</summary>
    internal WGPUCommandBuffer Take()
    {
        var h = _handle;
        _handle = default;
        return h;
    }

    // [wyrdmark-perf-render] the wrapper of a finished encoder lives from Finish to Submit (every caller submits at once): Submit
    // hands it back here and the next Finish reuses it — no allocation per command buffer (Finish and Submit run on the main
    // thread and on the submission thread)
    private static readonly Stack<WgpuCommandBuffer> _free = new();
    internal static WgpuCommandBuffer Rent(WGPUCommandBuffer h)
    {
        WgpuCommandBuffer? w = null;
        lock (_free)
        if (_free.Count > 0)
            w = _free.Pop();
        if (w == null)
            return new WgpuCommandBuffer(h);
        w._handle = h;
        return w;
    }
    /// <summary>After <see cref="Take"/> (the native buffer is the queue's now): reuse the wrapper.</summary>
    internal void Recycle()
    {
        if (!_handle.IsNull || IsDisposed)
            return;
        lock (_free)
        if (_free.Count < 64)
            _free.Push(this);
    }
    protected override void Release()
    {
        if (!_handle.IsNull)
        {
            Wgpu.CommandBufferRelease(_handle);
            _handle = default;
        }
    }
}

public sealed unsafe class WgpuCommandEncoder : GpuCommandEncoder
{
    private readonly WgpuDevice _d;
    internal WGPUCommandEncoder Handle;
    /// <summary>[malleus-perf] Passes begun on this encoder and not ended yet (see <see cref="GpuCommandEncoder.PassOpen"/>).</summary>
    internal int OpenPasses;
    public override bool PassOpen => OpenPasses > 0;
    /// <summary>[malleus-perf] The passes begun on this encoder and not ended (at most a couple: a pass locks the encoder).</summary>
    internal readonly List<GpuObjectPass> Open = new(2);
    /// <summary>[malleus-perf] End every pass still open (a recorder that threw between Begin and End left it): the encoder can
    /// be finished again. Returns how many were ended.</summary>
    public override int EndOpenPasses()
    {
        int n = 0;
        for (int i = Open.Count - 1; i >= 0; i--)
        {
            Open[i].ForceEnd();
            n++;
        }
        Open.Clear();
        OpenPasses = 0;
        return n;
    }

    internal WgpuCommandEncoder(WgpuDevice d, string? label)
    {
        _d = d;
        Init(label);
    }

    private void Init(string? label)
    {
        Utf8Scratch? s = null;
        var cd = new WGPUCommandEncoderDescriptor { Label = Utf8Scratch.Transient(_d.LabelTransient, label, ref s) };
        Handle = Wgpu.DeviceCreateCommandEncoder(_d.Device, &cd);
        s?.Dispose();
    }

    // [wyrdmark-ocean] finished encoder wrappers are reused (after the pass pool's cooling period): a frame's encoders no
    // longer allocate (a wrapper + its open-pass list, ~120 B per encoder — charged to whatever recorded the frame's first
    // GPU command, e.g. the ocean's compute pass)
    private static readonly PassPool<WgpuCommandEncoder> Pool = new();
    internal static WgpuCommandEncoder Take(WgpuDevice d, string? label)
    {
        var e = Pool.Take();
        if (e == null || !ReferenceEquals(e._d, d))
            return new WgpuCommandEncoder(d, label);
        e.OpenPasses = 0;
        e.Open.Clear();
        e.Init(label);
        return e;
    }

    public override GpuRenderPass BeginRenderPass(RenderPassDesc desc)
    {
        int n = desc.Color.Length;
        if (GpuTally.On)   // [mal1211-verse] (BDV_GPU_TALLY) a destroyed attachment
        {
            for (int i = 0; i < n; i++)
            {
                GpuNames.CheckLive(desc.Color[i].View?.Texture, $"pass '{desc.Label}' colour");
                GpuNames.CheckLive(desc.Color[i].Resolve?.Texture, $"pass '{desc.Label}' resolve");
            }
            GpuNames.CheckLive(desc.Depth?.View?.Texture, $"pass '{desc.Label}' depth");
        }
        var ca = stackalloc WGPURenderPassColorAttachment[Math.Max(1, n)];
        for (int i = 0; i < n; i++)
        {
            var c = desc.Color[i];
            ca[i] = new WGPURenderPassColorAttachment
            {
                View = ((WgpuTextureView)c.View).Handle,
                ResolveTarget = c.Resolve is WgpuTextureView r ? r.Handle : default,
                LoadOp = c.Load == LoadAction.Clear ? WGPULoadOp.Clear : WGPULoadOp.Load,
                StoreOp = c.Store == StoreAction.Store ? WGPUStoreOp.Store : WGPUStoreOp.Discard,
                ClearValue = new WGPUColor { R = c.ClearColor.X, G = c.ClearColor.Y, B = c.ClearColor.Z, A = c.ClearColor.W },
                DepthSlice = Wgpu.DepthSliceUndefined,
            };
        }
        Utf8Scratch? s = null;
        var rp = new WGPURenderPassDescriptor { Label = Utf8Scratch.Transient(_d.LabelTransient, desc.Label, ref s), ColorAttachmentCount = (nuint)n, ColorAttachments = ca };
        WGPURenderPassDepthStencilAttachment da;
        if (desc.Depth is { } d)
        {
            bool stencil = d.View.Texture.Format == GpuFormat.Depth24PlusStencil8;
            da = new WGPURenderPassDepthStencilAttachment
            {
                View = ((WgpuTextureView)d.View).Handle,
                DepthLoadOp = d.ReadOnly ? WGPULoadOp.Undefined : d.Load == LoadAction.Clear ? WGPULoadOp.Clear : WGPULoadOp.Load,
                DepthStoreOp = d.ReadOnly ? WGPUStoreOp.Undefined : d.Store == StoreAction.Store ? WGPUStoreOp.Store : WGPUStoreOp.Discard,
                DepthClearValue = d.ClearDepth,
                DepthReadOnly = d.ReadOnly,
                // [wave 3] stencil load / clear value (null = cleared to 0, as before)
                StencilLoadOp = !stencil ? WGPULoadOp.Undefined : d.StencilLoad == LoadAction.Load ? WGPULoadOp.Load : WGPULoadOp.Clear,
                StencilStoreOp = stencil ? WGPUStoreOp.Store : WGPUStoreOp.Undefined,
                StencilClearValue = d.ClearStencil & 0xFF,
                StencilReadOnly = !stencil,
            };
            rp.DepthStencilAttachment = &da;
        }
        // [wave 3] pass timestamps
        WGPUPassTimestampWrites tw;
        if (desc.Timestamps is WgpuQuerySet qs && (desc.TimestampBegin >= 0 || desc.TimestampEnd >= 0))
        {
            tw = new WGPUPassTimestampWrites
            {
                QuerySet = qs.Handle,
                BeginningOfPassWriteIndex = desc.TimestampBegin >= 0 ? (uint)desc.TimestampBegin : Wgpu.QuerySetIndexUndefined,
                EndOfPassWriteIndex = desc.TimestampEnd >= 0 ? (uint)desc.TimestampEnd : Wgpu.QuerySetIndexUndefined,
            };
            rp.TimestampWrites = &tw;
        }
        if (MetalTimeline.Logging)
            MetalTimeline.LogOp('R', desc.Label, desc.TimestampEnd >= 0);   // [wyrdmark-gpuprof]
        var pass = WgpuRenderPass.Take(_d, Wgpu.CommandEncoderBeginRenderPass(Handle, &rp));
        s?.Dispose();
        pass.Owner = this;
        OpenPasses++;
        Open.Add(pass);   // [malleus-perf]
        return pass;
    }

    public override GpuComputePass BeginComputePass(string? label = null) => BeginComputePass(label, null, -1, -1);

    public override GpuComputePass BeginComputePass(string? label, GpuQuerySet? timestamps, int begin, int end)
    {
        Utf8Scratch? s = null;
        var cd = new WGPUComputePassDescriptor { Label = Utf8Scratch.Transient(_d.LabelTransient, label, ref s) };
        WGPUPassTimestampWrites tw;   // [wave 3]
        if (timestamps is WgpuQuerySet qs && (begin >= 0 || end >= 0))
        {
            tw = new WGPUPassTimestampWrites
            {
                QuerySet = qs.Handle,
                BeginningOfPassWriteIndex = begin >= 0 ? (uint)begin : Wgpu.QuerySetIndexUndefined,
                EndOfPassWriteIndex = end >= 0 ? (uint)end : Wgpu.QuerySetIndexUndefined,
            };
            cd.TimestampWrites = &tw;
        }
        if (MetalTimeline.Logging)
            MetalTimeline.LogOp('C', label, end >= 0);   // [wyrdmark-gpuprof]
        var pass = WgpuComputePass.Take(Wgpu.CommandEncoderBeginComputePass(Handle, &cd));
        s?.Dispose();
        pass.Owner = this;
        OpenPasses++;
        Open.Add(pass);   // [malleus-perf]
        return pass;
    }

    public override void CopyBufferToBuffer(GpuBuffer src, ulong srcOffset, GpuBuffer dst, ulong dstOffset, ulong size)
    {
        if (MetalTimeline.Logging)
            MetalTimeline.LogOp('b', src.Label + "→" + dst.Label, false);   // [wyrdmark-gpuprof]
        Wgpu.CommandEncoderCopyBufferToBuffer(Handle, ((WgpuBuffer)src).Handle, srcOffset, ((WgpuBuffer)dst).Handle, dstOffset, size);
    }

    public override void ClearBuffer(GpuBuffer buffer, ulong offset = 0, ulong size = ulong.MaxValue)
    {
        if (MetalTimeline.Logging)
            MetalTimeline.LogOp('z', buffer.Label, false);   // [wyrdmark-gpuprof]
        Wgpu.CommandEncoderClearBuffer(Handle, ((WgpuBuffer)buffer).Handle, offset, size == ulong.MaxValue ? buffer.Size - offset : size);
    }

    public override void CopyTextureToTexture(GpuTexture src, GpuTexture dst, int width, int height, int srcMip = 0, int dstMip = 0, int srcLayer = 0, int dstLayer = 0)
    {
        if (GpuTally.On)
        {
            GpuNames.CheckLive(src, "copy src");
            GpuNames.CheckLive(dst, "copy dst");
        }   // [mal1211-verse]
        var s = new WGPUTexelCopyTextureInfo { Texture = ((WgpuTexture)src).Handle, MipLevel = (uint)srcMip, Origin = new WGPUOrigin3D { Z = (uint)srcLayer }, Aspect = WGPUTextureAspect.All };
        var t = new WGPUTexelCopyTextureInfo { Texture = ((WgpuTexture)dst).Handle, MipLevel = (uint)dstMip, Origin = new WGPUOrigin3D { Z = (uint)dstLayer }, Aspect = WGPUTextureAspect.All };
        var e = new WGPUExtent3D { Width = (uint)width, Height = (uint)height, DepthOrArrayLayers = 1 };
        if (MetalTimeline.Logging)
            MetalTimeline.LogOp('t', src.Label + "→" + dst.Label, false);   // [wyrdmark-gpuprof]
        Wgpu.CommandEncoderCopyTextureToTexture(Handle, &s, &t, &e);
    }

    public override void CopyTextureLayers(GpuTexture src, GpuTexture dst, int width, int height, int srcMip, int dstMip, int layers)   // [malleus-perf2]
    {
        if (GpuTally.On)
        {
            GpuNames.CheckLive(src, "copy layers src");
            GpuNames.CheckLive(dst, "copy layers dst");
        }   // [mal1211-verse]
        var s = new WGPUTexelCopyTextureInfo { Texture = ((WgpuTexture)src).Handle, MipLevel = (uint)srcMip, Aspect = WGPUTextureAspect.All };
        var t = new WGPUTexelCopyTextureInfo { Texture = ((WgpuTexture)dst).Handle, MipLevel = (uint)dstMip, Aspect = WGPUTextureAspect.All };
        var e = new WGPUExtent3D { Width = (uint)width, Height = (uint)height, DepthOrArrayLayers = (uint)layers };
        Wgpu.CommandEncoderCopyTextureToTexture(Handle, &s, &t, &e);
    }

    public override void ResolveQuerySet(GpuQuerySet set, int first, int count, GpuBuffer dst, ulong offset)
    {
        if (MetalTimeline.Logging)
            MetalTimeline.LogOp('q', "resolve", false);   // [wyrdmark-gpuprof]
        Wgpu.CommandEncoderResolveQuerySet(Handle, ((WgpuQuerySet)set).Handle, (uint)first, (uint)count, ((WgpuBuffer)dst).Handle, offset);
    }

    public override GpuCommandBuffer Finish()
    {
        // [malleus-perf] finishing a locked encoder is a validation error, and submitting the result makes wgpu-native
        // abort the process ("Encoder is locked by a previously created render/compute pass"): name the caller instead
        if (OpenPasses > 0)
        {
            _d.ReportLockedFinish();
            EndOpenPasses();
        }
        if (MetalTimeline.Logging)
            MetalTimeline.LogOp('F', null, false);   // [wyrdmark-gpuprof]
        var cd = new WGPUCommandBufferDescriptor { Label = WGPUStringView.Null };
        var cb = Wgpu.CommandEncoderFinish(Handle, &cd);
        Wgpu.CommandEncoderRelease(Handle);
        Handle = default;
        Pool.Return(this);   // [wyrdmark-ocean] (Finish is the wrapper's last use)
        return WgpuCommandBuffer.Rent(cb);   // [wyrdmark-perf-render]
    }
}

/// <summary>[malleus-perf] Ended pass wrappers, reused only after <see cref="Cooling"/> later passes ended (a fixed ring: no
/// allocation per pass once warm).</summary>
internal sealed class PassPool<T> where T : class
{
    public const int Cooling = 6;
    private readonly T?[] _ring = new T?[16];
    private int _head, _count;
    private readonly object _lock = new();
    public T? Take()
    {
        lock (_lock)
        {
            if (_count <= Cooling)
                return null;
            var w = _ring[_head];
            _ring[_head] = null;
            _head = (_head + 1) % _ring.Length;
            _count--;
            return w;
        }
    }
    public void Return(T w)
    {
        lock (_lock)
        {
            if (_count == _ring.Length)
                return;   // full: let it go
            _ring[(_head + _count) % _ring.Length] = w;
            _count++;
        }
    }
}

internal static class PassPool
{
    private static int _reports;
    /// <summary>A command on an ended pass, dropped: the caller kept a pass after something ended it.</summary>
    public static void ReportStale(string kind, string what)
    {
        if (Interlocked.Increment(ref _reports) <= 5)
            Console.Error.WriteLine($"[webgpu] {what} on an ended {kind} (dropped: wgpu-native aborts on a null pass) — the caller kept the pass after it was ended:\n{Environment.StackTrace}");
    }
}

/// <summary>[malleus-perf] A pass wrapper its encoder can end by force (<see cref="WgpuCommandEncoder.EndOpenPasses"/>).</summary>
internal interface GpuObjectPass
{
    void ForceEnd();
}

public sealed unsafe class WgpuRenderPass : GpuRenderPass, GpuObjectPass
{
    private readonly WgpuDevice _d;
    private WGPURenderPassEncoder _e;

    internal WgpuRenderPass(WgpuDevice d, WGPURenderPassEncoder e)
    {
        _d = d;
        _e = e;
    }
    /// <summary>[malleus-perf] The encoder this pass locks until <see cref="End"/>.</summary>
    internal WgpuCommandEncoder? Owner;
    /// <summary>[pipeline] Ended wrappers waiting to be reused (no allocation per pass). [malleus-perf] A ring: a wrapper is
    /// reused only after <see cref="PassPool.Cooling"/> later passes have ended, so code that keeps using a pass after its
    /// End (a stale local across a call that ended it) meets a null pass — dropped and named (<see cref="Stale"/>) — instead
    /// of recording into the next pass, or making wgpu-native abort the process ("invalid render pass").</summary>
    private static readonly PassPool<WgpuRenderPass> Pool = new();
    internal static WgpuRenderPass Take(WgpuDevice d, WGPURenderPassEncoder e)
    {
        var w = Pool.Take();
        if (w == null || !ReferenceEquals(w._d, d))
            return new WgpuRenderPass(d, e);
        w._e = e;
        return w;
    }
    /// <summary>[malleus-perf] A call on an ended pass: never reaches wgpu (a null pass aborts the process); reported.</summary>
    private bool Stale(string what)
    {
        if (!_e.IsNull)
            return false;
        PassPool.ReportStale("render pass", what);
        return true;
    }

    public override void SetPipeline(GpuRenderPipeline pipeline)
    {
        if (Stale("SetPipeline"))
            return;
        Wgpu.RenderPassEncoderSetPipeline(_e, ((WgpuRenderPipeline)pipeline).Handle);
    }

    public override void SetBindGroup(int index, GpuBindGroup group, ReadOnlySpan<uint> dynamicOffsets)
    {
        if (Stale("SetBindGroup"))
            return;   // [malleus-perf]
        if (GpuTally.On)
            ((WgpuBindGroup)group).TallyCheck("render SetBindGroup");   // [mal1211-verse]
        fixed (uint* p = dynamicOffsets)
            Wgpu.RenderPassEncoderSetBindGroup(_e, (uint)index, ((WgpuBindGroup)group).Handle, (nuint)dynamicOffsets.Length, p);
    }

    public override void SetVertexBuffer(int slot, GpuBuffer buffer, ulong offset = 0, ulong size = ulong.MaxValue)
    {
        if (Stale("SetVertexBuffer"))
            return;
        Wgpu.RenderPassEncoderSetVertexBuffer(_e, (uint)slot, ((WgpuBuffer)buffer).Handle, offset, size == ulong.MaxValue ? buffer.Size - offset : size);
    }

    public override void SetIndexBuffer(GpuBuffer buffer, IndexFormat format, ulong offset = 0, ulong size = ulong.MaxValue)
    {
        if (Stale("SetIndexBuffer"))
            return;
        Wgpu.RenderPassEncoderSetIndexBuffer(_e, ((WgpuBuffer)buffer).Handle, format == IndexFormat.Uint16 ? WGPUIndexFormat.Uint16 : WGPUIndexFormat.Uint32, offset, size == ulong.MaxValue ? buffer.Size - offset : size);
    }

    public override void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
    {
        if (Stale("Draw"))
            return;
        Wgpu.RenderPassEncoderDraw(_e, (uint)vertexCount, (uint)instanceCount, (uint)firstVertex, (uint)firstInstance);
    }

    public override void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0)
    {
        if (Stale("DrawIndexed"))
            return;
        Wgpu.RenderPassEncoderDrawIndexed(_e, (uint)indexCount, (uint)instanceCount, (uint)firstIndex, baseVertex, (uint)firstInstance);
    }

    public override void DrawIndirect(GpuBuffer args, ulong offset)
    {
        if (Stale("DrawIndirect"))
            return;
        Wgpu.RenderPassEncoderDrawIndirect(_e, ((WgpuBuffer)args).Handle, offset);
    }
    public override void DrawIndexedIndirect(GpuBuffer args, ulong offset)
    {
        if (Stale("DrawIndexedIndirect"))
            return;
        Wgpu.RenderPassEncoderDrawIndexedIndirect(_e, ((WgpuBuffer)args).Handle, offset);
    }

    public override void MultiDrawIndexedIndirect(GpuBuffer args, ulong offset, int count)
    {
        if (Stale("MultiDrawIndexedIndirect"))
            return;   // [malleus-perf]
        if (_d.Caps.MultiDrawIndirect)
            Wgpu.RenderPassEncoderMultiDrawIndexedIndirect(_e, ((WgpuBuffer)args).Handle, offset, (uint)count);
        else
        for (int i = 0; i < count; i++)
            DrawIndexedIndirect(args, offset + (ulong)(i * 20));
    }

    public override void SetViewport(float x, float y, float w, float h, float minDepth = 0, float maxDepth = 1)
    {
        if (Stale("SetViewport"))
            return;
        Wgpu.RenderPassEncoderSetViewport(_e, x, y, w, h, minDepth, maxDepth);
    }   // GL-in-memory: GL's bottom-left y is the memory row

    public override void SetScissor(int x, int y, int w, int h)
    {
        if (Stale("SetScissor"))
            return;
        Wgpu.RenderPassEncoderSetScissorRect(_e, (uint)x, (uint)y, (uint)w, (uint)h);
    }

    public override void SetBlendConstant(Vector4 c)
    {
        if (Stale("SetBlendConstant"))
            return;   // [malleus-perf]
        var col = new WGPUColor { R = c.X, G = c.Y, B = c.Z, A = c.W };
        Wgpu.RenderPassEncoderSetBlendConstant(_e, &col);
    }

    public override void SetStencilReference(uint reference)
    {
        if (Stale("SetStencilReference"))
            return;
        Wgpu.RenderPassEncoderSetStencilReference(_e, reference);
    }   // [wave 3]

    /// <summary>Backend-specific: write immediates (push constants) for the following draws
    /// (<see cref="WgpuDevice.CreatePipelineLayout(int, GpuBindGroupLayout[])"/>). Offset and size: multiples of 4.</summary>
    public void SetImmediates(uint offset, ReadOnlySpan<byte> data)
    {
        if (Stale("SetImmediates"))
            return;   // [malleus-perf]
        fixed (byte* p = data)
            Wgpu.RenderPassEncoderSetImmediates(_e, offset, p, (nuint)data.Length);
    }

    public override void ExecuteBundles(ReadOnlySpan<GpuRenderBundle> bundles)
    {
        if (Stale("ExecuteBundles"))
            return;   // [malleus-perf]
        var p = stackalloc WGPURenderBundle[Math.Max(1, bundles.Length)];
        for (int i = 0; i < bundles.Length; i++)
            p[i] = ((WgpuRenderBundle)bundles[i]).Handle;
        Wgpu.RenderPassEncoderExecuteBundles(_e, (nuint)bundles.Length, p);
    }

    public override void End()
    {
        if (_e.IsNull)
            return;
        Wgpu.RenderPassEncoderEnd(_e);
        Wgpu.RenderPassEncoderRelease(_e);
        _e = default;
        if (Owner != null)
        {
            Owner.OpenPasses--;
            Owner.Open.Remove(this);
            Owner = null;
        }   // [malleus-perf]
        Pool.Return(this);   // [pipeline] (End is the wrapper's last use) [malleus-perf] after a cooling period
    }
    /// <summary>[malleus-perf] End the native pass without returning the wrapper to the pool (its recorder may still hold it:
    /// further calls on it go to a null pass and are dropped by <see cref="End"/>'s guard only).</summary>
    void GpuObjectPass.ForceEnd()
    {
        if (_e.IsNull)
            return;
        Wgpu.RenderPassEncoderEnd(_e);
        Wgpu.RenderPassEncoderRelease(_e);
        _e = default;
        Owner = null;
    }
}

public sealed unsafe class WgpuComputePass : GpuComputePass, GpuObjectPass
{
    private WGPUComputePassEncoder _e;
    internal WgpuComputePass(WGPUComputePassEncoder e)
    {
        _e = e;
    }
    /// <summary>[malleus-perf] The encoder this pass locks until <see cref="End"/>.</summary>
    internal WgpuCommandEncoder? Owner;
    /// <summary>[pipeline] Ended wrappers waiting to be reused (no allocation per compute pass) — [malleus-perf] a cooling ring,
    /// see <see cref="WgpuRenderPass"/>.</summary>
    private static readonly PassPool<WgpuComputePass> Pool = new();
    internal static WgpuComputePass Take(WGPUComputePassEncoder e)
    {
        var w = Pool.Take();
        if (w == null)
            return new WgpuComputePass(e);
        w._e = e;
        return w;
    }
    private bool Stale(string what)
    {
        if (!_e.IsNull)
            return false;
        PassPool.ReportStale("compute pass", what);
        return true;
    }

    public override void SetPipeline(GpuComputePipeline pipeline)
    {
        if (Stale("SetPipeline"))
            return;
        Wgpu.ComputePassEncoderSetPipeline(_e, ((WgpuComputePipeline)pipeline).Handle);
    }
    public override void SetBindGroup(int index, GpuBindGroup group, ReadOnlySpan<uint> dynamicOffsets)
    {
        if (Stale("SetBindGroup"))
            return;   // [malleus-perf]
        if (GpuTally.On)
            ((WgpuBindGroup)group).TallyCheck("compute SetBindGroup");   // [mal1211-verse]
        fixed (uint* p = dynamicOffsets)
            Wgpu.ComputePassEncoderSetBindGroup(_e, (uint)index, ((WgpuBindGroup)group).Handle, (nuint)dynamicOffsets.Length, p);
    }
    public override void Dispatch(int x, int y = 1, int z = 1)
    {
        if (Stale("Dispatch"))
            return;
        Wgpu.ComputePassEncoderDispatchWorkgroups(_e, (uint)x, (uint)y, (uint)z);
    }
    public override void DispatchIndirect(GpuBuffer args, ulong offset)
    {
        if (Stale("DispatchIndirect"))
            return;
        Wgpu.ComputePassEncoderDispatchWorkgroupsIndirect(_e, ((WgpuBuffer)args).Handle, offset);
    }
    public override void End()
    {
        if (_e.IsNull)
            return;
        Wgpu.ComputePassEncoderEnd(_e);
        Wgpu.ComputePassEncoderRelease(_e);
        _e = default;
        if (Owner != null)
        {
            Owner.OpenPasses--;
            Owner.Open.Remove(this);
            Owner = null;
        }   // [malleus-perf]
        Pool.Return(this);   // [pipeline] (End is the wrapper's last use) [malleus-perf] after a cooling period
    }
    void GpuObjectPass.ForceEnd()   // [malleus-perf] (see WgpuRenderPass)
    {
        if (_e.IsNull)
            return;
        Wgpu.ComputePassEncoderEnd(_e);
        Wgpu.ComputePassEncoderRelease(_e);
        _e = default;
        Owner = null;
    }
}

public sealed unsafe class WgpuRenderBundle : GpuRenderBundle
{
    internal WGPURenderBundle Handle;
    internal WgpuRenderBundle(WGPURenderBundle h)
    {
        Handle = h;
    }
    protected override void Release()
    {
        if (!Handle.IsNull)
        {
            Wgpu.RenderBundleRelease(Handle);
            Handle = default;
        }
    }
}

public sealed unsafe class WgpuRenderBundleEncoder : GpuRenderBundleEncoder
{
    private WGPURenderBundleEncoder _e;
    private readonly WgpuDevice _d;

    internal WgpuRenderBundleEncoder(WgpuDevice d, RenderBundleEncoderDesc desc)
    {
        _d = d;
        int n = desc.ColorFormats.Length;
        var f = stackalloc WGPUTextureFormat[Math.Max(1, n)];
        for (int i = 0; i < n; i++)
            f[i] = WgpuDevice.Fmt(desc.ColorFormats[i]);
        Utf8Scratch? s = null;
        var bd = new WGPURenderBundleEncoderDescriptor
        {
            Label = Utf8Scratch.Transient(d.LabelTransient, desc.Label, ref s),
            ColorFormatCount = (nuint)n,
            ColorFormats = f,
            DepthStencilFormat = WgpuDevice.Fmt(desc.DepthFormat),
            SampleCount = (uint)Math.Max(1, desc.SampleCount),
            DepthReadOnly = desc.DepthReadOnly,
            StencilReadOnly = true,
        };
        _e = Wgpu.DeviceCreateRenderBundleEncoder(d.Device, &bd);
        s?.Dispose();
    }

    public override void SetPipeline(GpuRenderPipeline pipeline) => Wgpu.RenderBundleEncoderSetPipeline(_e, ((WgpuRenderPipeline)pipeline).Handle);
    public override void SetBindGroup(int index, GpuBindGroup group, ReadOnlySpan<uint> dynamicOffsets)
    {
        fixed (uint* p = dynamicOffsets)
            Wgpu.RenderBundleEncoderSetBindGroup(_e, (uint)index, ((WgpuBindGroup)group).Handle, (nuint)dynamicOffsets.Length, p);
    }
    public override void SetVertexBuffer(int slot, GpuBuffer buffer, ulong offset = 0, ulong size = ulong.MaxValue)
        => Wgpu.RenderBundleEncoderSetVertexBuffer(_e, (uint)slot, ((WgpuBuffer)buffer).Handle, offset, size == ulong.MaxValue ? buffer.Size - offset : size);
    public override void SetIndexBuffer(GpuBuffer buffer, IndexFormat format, ulong offset = 0, ulong size = ulong.MaxValue)
        => Wgpu.RenderBundleEncoderSetIndexBuffer(_e, ((WgpuBuffer)buffer).Handle, format == IndexFormat.Uint16 ? WGPUIndexFormat.Uint16 : WGPUIndexFormat.Uint32, offset, size == ulong.MaxValue ? buffer.Size - offset : size);
    public override void Draw(int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0)
        => Wgpu.RenderBundleEncoderDraw(_e, (uint)vertexCount, (uint)instanceCount, (uint)firstVertex, (uint)firstInstance);
    public override void DrawIndexed(int indexCount, int instanceCount = 1, int firstIndex = 0, int baseVertex = 0, int firstInstance = 0)
        => Wgpu.RenderBundleEncoderDrawIndexed(_e, (uint)indexCount, (uint)instanceCount, (uint)firstIndex, baseVertex, (uint)firstInstance);
    public override void DrawIndirect(GpuBuffer args, ulong offset) => Wgpu.RenderBundleEncoderDrawIndirect(_e, ((WgpuBuffer)args).Handle, offset);
    public override void DrawIndexedIndirect(GpuBuffer args, ulong offset) => Wgpu.RenderBundleEncoderDrawIndexedIndirect(_e, ((WgpuBuffer)args).Handle, offset);

    public override GpuRenderBundle Finish()
    {
        var bd = new WGPURenderBundleDescriptor { Label = WGPUStringView.Null };
        var b = Wgpu.RenderBundleEncoderFinish(_e, &bd);
        Wgpu.RenderBundleEncoderRelease(_e);
        _e = default;
        return _d.Track(new WgpuRenderBundle(b));
    }
}

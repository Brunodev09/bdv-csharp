using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine.Rhi.Shaders;

/// <summary>[webgpu] A GL-style GLSL program running on any RHI backend — the migration bridge for the engine's
/// <see cref="Shader"/> code. Takes the original GLSL (loose uniforms, combined samplers), translates it once
/// (<see cref="GlslTranslator"/>), and keeps GL's programming model on top of explicit resources:
/// <list type="bullet">
/// <item><c>SetUniform(name, value)</c> writes into CPU copies of the std140 blocks (a cached <see cref="UniformHandle"/>
/// skips the name lookup); values persist like GL program state;</item>
/// <item><see cref="Bind"/> uploads only the blocks that changed to the frame's <see cref="UniformRing"/> and binds group 0
/// with their dynamic offsets — so a per-object draw re-sends the small object block, not the 4 KB light block;</item>
/// <item>samplers: <c>SetUniform("u_diffuse", unit)</c> + <see cref="GpuTextureUnits"/> (GL's Activate(unit)) or
/// <see cref="SetTexture"/>; group 1 bind groups are cached per distinct texture set;</item>
/// <item>buffer textures (<c>samplerBuffer</c>): <see cref="SetStorageBuffer"/> with the sampler's name — a read-only
/// storage buffer in group 2 on WebGPU, the same buffer as a buffer texture on the RHI's GL backend;</item>
/// <item>vertex inputs a mesh doesn't provide read a constant (GL's generic attribute: white for colours, else 0,0,0,1).</item>
/// </list>
/// The same object runs on the GL backend (the translator's GL flavour, same blocks) and on WebGPU (SPIR-V).</summary>
public sealed class GpuGlslProgram : IDisposable, IUniformTarget
{
    public string Name
    {
        get;
    }
    public TranslatedProgram Source
    {
        get;
    }
    public ProgramLayout Layout => Source.Layout;
    public GpuShaderModule Vertex
    {
        get;
    }
    public GpuShaderModule Fragment
    {
        get;
    }
    /// <summary>Group 0: the frame-frequency uniform blocks (may be empty).</summary>
    public GpuBindGroupLayout FrameLayout
    {
        get;
    }
    /// <summary>Group 1: the material blocks, then the textures and samplers.</summary>
    public GpuBindGroupLayout MaterialLayout
    {
        get;
    }
    /// <summary>Group 2: the object-frequency blocks (may be empty).</summary>
    public GpuBindGroupLayout ObjectLayout
    {
        get;
    }
    /// <summary>Group 3: the program's buffer textures as read-only storage buffers; null when it has none (the pipeline
    /// layout then has three groups).</summary>
    public GpuBindGroupLayout? StorageLayout
    {
        get;
    }
    public GpuPipelineLayout PipelineLayout
    {
        get;
    }

    private readonly GpuDevice _d;
    private readonly byte[][] _blocks;
    private readonly bool[] _dirty;
    private readonly uint[] _offsets;
    private long _uploadedFrame = -1;
    private readonly int[] _texUnit;                      // per Layout.Textures entry: GL unit (-1 = SetTexture)
    private readonly (GpuTextureView? view, GpuSampler? sampler)[] _direct;
    private readonly Dictionary<string, int> _texIndex = new();
    private readonly Dictionary<string, UniformHandle> _handles = new();
    private readonly Dictionary<TexKey, GpuBindGroup> _texGroups = new();
    private readonly Dictionary<(GpuBuffer, int), GpuBindGroup> _ringGroups = new();   // (ring buffer, group 0 | 2)
    /// <summary>Block indices of groups 0 / 1 / 2, in binding order.</summary>
    private readonly int[][] _groupBlocks;
    // what this program last bound on the current pass (see Bind's bindEpoch)
    private long _boundEpoch = long.MinValue;
    private GpuBuffer? _boundRing;
    private readonly bool[] _groupDirty = new bool[3];
    private GpuBindGroup? _boundMaterial, _boundStorage;
    private readonly record struct PipeKey(string Buffers, int Formats, int FormatCount, GpuFormat Depth, int Blend, CullMode Cull, FrontFace Front,
                                            bool DepthWrite, CompareFunction DepthCompare, PrimitiveTopology Topology, int Bias, float Slope, int Mask, int Strip,
                                            int Stencil, int Samples, GpuPolygonMode Poly);   // [wave 3] stencil test, MSAA, wireframe
    private readonly Dictionary<PipeKey, GpuRenderPipeline> _pipelines = new();
    /// <summary>[wyrdmark-perf-render] The states this program has a pipeline for, in creation order (a hook switch prepares the
    /// same ones for the other program: <see cref="PipelinePrecache.Prepare"/>). Owner thread only.</summary>
    internal readonly List<PipelineState> States = new();
    private GpuBuffer? _defaults;
    private readonly Dictionary<string, int> _storageIndex = new();
    private readonly (GpuBuffer? buffer, ulong offset, ulong size)[] _storage = Array.Empty<(GpuBuffer?, ulong, ulong)>();
    private readonly Dictionary<StorageKey, GpuBindGroup> _storageGroups = new();
    private GpuBindGroup? _lastStorageGroup;
    private int _storageState, _lastStorageState = -1;
    /// <summary>[phase B] GL unit each buffer texture's sampler uniform names (SetUniform(name, unit)); a buffer bound to that
    /// unit in <see cref="GpuTextureUnits"/> (glTexBuffer through RhiGl) feeds it unless SetStorageBuffer bound one.</summary>
    private readonly int[] _storageUnit = Array.Empty<int>();
    private GpuTextureUnits? _lastSUnits;
    private int _lastSUnitsVersion = -1;

    /// <summary>[perf-gpu] Experiment (<c>BDV_WGPU_FRAG_GLSL=&lt;substring of the program name&gt;</c>, e.g. <c>ap-scene</c>, or <c>*</c>):
    /// the matching programs' fragment stage goes to naga's own GLSL front end (the Vulkan GLSL 450 the translator emits) instead
    /// of shaderc -O0 SPIR-V, to compare the Metal code each path yields. Falls back to SPIR-V when naga rejects it. Off by default.</summary>
    private static readonly string? _nagaGlsl = Environment.GetEnvironmentVariable("BDV_WGPU_FRAG_GLSL");
    private static GpuShaderModule? NagaGlslFragment(GpuDevice d, string name, TranslatedProgram src)
    {
        if (_nagaGlsl == null || d is not WebGpu.WgpuDevice wd || src.VulkanFragment == null)
            return null;
        if (_nagaGlsl != "*" && !name.Contains(_nagaGlsl, StringComparison.Ordinal))
            return null;
        try
        {
            var m = wd.CreateShaderModuleGlsl(ShaderStage.Fragment, src.VulkanFragment, name + ".fs (naga glsl)");
            Console.WriteLine($"[naga-glsl] {name}: fragment from GLSL");
            return m;
        }
        catch (Exception e) { Console.WriteLine($"[naga-glsl] {name}: rejected ({e.Message.Split('\n')[0]}), SPIR-V instead"); return null; }
    }

    private GpuGlslProgram(GpuDevice d, string name, TranslatedProgram src)
    {
        _d = d;
        Name = name;
        Source = src;
        var L = src.Layout;
        CheckBudget(d, name, L);   // [integration] one clear line instead of wgpu's "Validation Error" on the layout (before any GPU object)
        bool gl = d.Backend == GraphicsBackend.Gl;
        Vertex = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Glsl = gl ? src.GlVertex : null, Spirv = gl ? null : src.SpirvVertex, Label = name + ".vs" });
        Fragment = NagaGlslFragment(d, name, src) ?? d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Glsl = gl ? src.GlFragment : null, Spirv = gl ? null : src.SpirvFragment, Label = name + ".fs" });
        FragmentHasNoEffect = NoEffectFragment(src);   // [wyrdmark-gpuprof]
        // [malleus-memdiet] the modules exist: the program keeps its translation's layout and notes, not its four GLSL texts and two
        // SPIR-V blobs (~0.2–0.5 MB a program, nothing reads them again; the translation caches keep their own copy while they
        // hold one)
        if (!KeepSource)
            Source = new TranslatedProgram { Name = src.Name, Layout = src.Layout, Issues = src.Issues };
        if (MemCensusOn)
        lock (_live)
            _live.Add(new WeakReference<GpuGlslProgram>(this));   // [malleus-memdiet] (diagnostics)

        // [phase B] one bind group per update frequency (ProgramLayout): frame / material + textures / object / storage
        var groupEntries = new[] { new List<BindGroupLayoutEntry>(), new List<BindGroupLayoutEntry>(), new List<BindGroupLayoutEntry>() };
        var groupBlocks = new[] { new List<int>(), new List<int>(), new List<int>() };
        for (int i = 0; i < L.Blocks.Count; i++)
        {
            var b = L.Blocks[i];
            groupEntries[b.Group].Add(BindGroupLayoutEntry.Uniform(b.Binding, Vis(b.Stages), dynamic: true, minSize: (ulong)b.Size, glName: b.Name));
            groupBlocks[b.Group].Add(i);
        }
        _groupBlocks = new[] { groupBlocks[0].ToArray(), groupBlocks[1].ToArray(), groupBlocks[2].ToArray() };
        foreach (var t in L.Textures)
        {
            var st = t.SampleKind switch
            {
                TextureSampleKind.UnfilterableFloat => TextureSampleType.UnfilterableFloat,
                TextureSampleKind.Depth => TextureSampleType.Depth,
                TextureSampleKind.Sint => TextureSampleType.Sint,
                TextureSampleKind.Uint => TextureSampleType.Uint,
                _ => TextureSampleType.Float,
            };
            var dim = t.Dim switch
            {
                TextureDim.Cube => TextureDimension.Cube,
                TextureDim.D2Array => TextureDimension.D2Array,
                TextureDim.D3 => TextureDimension.D3,
                TextureDim.CubeArray => TextureDimension.CubeArray /* [shadows] */,
                _ => TextureDimension.D2
            };
            groupEntries[ProgramLayout.TextureGroup].Add(BindGroupLayoutEntry.Texture(t.TextureBinding, Vis(t.Stages), st, dim, glName: t.Name));
            if (t.SharedSampler != null)
                continue;   // [integration] read through a shared engine sampler (below)
            _ownSamplers++;
            var sk = t.Comparison ? SamplerBindingType.Comparison : st is TextureSampleType.Float ? SamplerBindingType.Filtering : SamplerBindingType.NonFiltering;
            groupEntries[ProgramLayout.TextureGroup].Add(BindGroupLayoutEntry.Sampler(t.SamplerBinding, Vis(t.Stages), sk, glName: t.Name));
        }
        foreach (var si in L.SharedSamplers)
            groupEntries[ProgramLayout.TextureGroup].Add(BindGroupLayoutEntry.Sampler(si.Binding, Vis(si.Stages), si.Filtering ? SamplerBindingType.Filtering : SamplerBindingType.NonFiltering, glName: si.Name));
        FrameLayout = d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = groupEntries[0].ToArray(), Label = name + ".frame" });
        MaterialLayout = d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = groupEntries[1].ToArray(), Label = name + ".material" });
        ObjectLayout = d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = groupEntries[2].ToArray(), Label = name + ".object" });
        if (L.StorageBuffers.Count > 0)
        {
            var sbe = new BindGroupLayoutEntry[L.StorageBuffers.Count];
            for (int i = 0; i < sbe.Length; i++)
            {
                var sb = L.StorageBuffers[i];
                var texels = sb.BaseType switch
                {
                    GlslBaseType.Int => GlTexelBuffer.Sint4,
                    GlslBaseType.UInt => GlTexelBuffer.Uint4,
                    _ => GlTexelBuffer.Float4
                };
                sbe[i] = BindGroupLayoutEntry.TexelStorage(sb.Binding, Vis(sb.Stages), texels, sb.Name);
                _storageIndex[sb.Name] = i;
            }
            StorageLayout = d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = sbe, Label = name + ".storage" });
            _storage = new (GpuBuffer?, ulong, ulong)[sbe.Length];
            _storageUnit = new int[sbe.Length];
            PipelineLayout = d.CreatePipelineLayout(FrameLayout, MaterialLayout, ObjectLayout, StorageLayout);
        }
        else
            PipelineLayout = d.CreatePipelineLayout(FrameLayout, MaterialLayout, ObjectLayout);

        _blocks = new byte[L.Blocks.Count][];
        _dirty = new bool[L.Blocks.Count];
        _offsets = new uint[L.Blocks.Count];
        for (int i = 0; i < L.Blocks.Count; i++)
        {
            var b = L.Blocks[i];
            _blocks[i] = new byte[Math.Max(16, b.Size)];
            foreach (var f in b.Fields)
            if (f.Default is { } def)
                WriteDefault(_blocks[i], f, def);
            _dirty[i] = true;
        }
        _texUnit = new int[L.Textures.Count];
        _direct = new (GpuTextureView?, GpuSampler?)[L.Textures.Count];
        for (int i = 0; i < L.Textures.Count; i++)
        {
            _texIndex[L.Textures[i].Name] = i;
            _texUnit[i] = 0;
        }   // GL: an unset sampler reads unit 0
    }

    private int _ownSamplers;

    /// <summary>[integration] The program against the device's per-stage limits (textures, samplers): throws one readable line
    /// (the caller reports it and skips the program's draws) naming the material's and the frame's textures.</summary>
    private static void CheckBudget(GpuDevice d, string name, ProgramLayout L)
    {
        if (d.Backend != GraphicsBackend.WebGpu)
            return;
        foreach (var stage in new[] { ShaderStages.Fragment, ShaderStages.Vertex })
        {
            int tex = 0, samp = 0;
            var names = new List<string>();
            foreach (var t in L.Textures)
            if ((t.Stages & stage) != 0 || t.Stages == ShaderStages.None)
            {
                tex++;
                names.Add(t.Name);
                if (t.SharedSampler == null)
                    samp++;
            }
            foreach (var si in L.SharedSamplers)
            if ((si.Stages & stage) != 0 || si.Stages == ShaderStages.None)
                samp++;
            string st = stage == ShaderStages.Fragment ? "fragment" : "vertex";
            if (BdvEngine.SamplerBudget.Record && stage == ShaderStages.Fragment)
                BdvEngine.SamplerBudget.Add($"webgpu {name}: {st} textures {tex}, samplers {samp} ({L.SharedSamplers.Count} shared)");
            if (tex > d.Caps.MaxSampledTexturesPerStage)
                throw new InvalidOperationException(BdvEngine.SamplerBudget.Report("webgpu", name, null, st, "textures", tex, d.Caps.MaxSampledTexturesPerStage, names));
            if (samp > d.Caps.MaxSamplersPerStage)
                throw new InvalidOperationException(BdvEngine.SamplerBudget.Report("webgpu", name, null, st, "samplers", samp, d.Caps.MaxSamplersPerStage, names));
        }
    }

    private static ShaderStage Vis(ShaderStages s)
    {
        var r = ShaderStage.None;
        if ((s & ShaderStages.Vertex) != 0)
            r |= ShaderStage.Vertex;
        if ((s & ShaderStages.Fragment) != 0)
            r |= ShaderStage.Fragment;
        return r == ShaderStage.None ? ShaderStage.VertexFragment : r;
    }

    private static readonly GlslTranslateOptions GlOnly = new() { CompileSpirv = false };

    /// <summary>Create from an existing translation (throws when it has errors).</summary>
    public static GpuGlslProgram FromTranslated(GpuDevice d, string name, TranslatedProgram tp)
    {
        if (!tp.Ok)
            throw new InvalidOperationException($"GLSL program '{name}' does not translate: " + string.Join("; ", tp.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Message)));
        if (d.Backend == GraphicsBackend.WebGpu && (tp.SpirvVertex == null || tp.SpirvFragment == null))
            throw new InvalidOperationException($"GLSL program '{name}': no SPIR-V");
        return new GpuGlslProgram(d, name, tp);
    }

    /// <summary>Translate (cached per source pair) and create.</summary>
    public static GpuGlslProgram Create(GpuDevice d, string name, string vertexGlsl, string fragmentGlsl, GlslTranslateOptions? options = null)
    {
        // The GL backend runs the GL flavour: skip shaderc.
        if (options == null && d.Backend == GraphicsBackend.Gl)
            options = GlOnly;
        var tp = GlslProgramCache.Translate(name, vertexGlsl, fragmentGlsl, options);
        if (!tp.Ok)
            throw new InvalidOperationException($"GLSL program '{name}' does not translate: " + string.Join("; ", tp.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Message)));
        var prog = new GpuGlslProgram(d, name, tp);
        if (options == null)
        {
            prog.SourceVs = vertexGlsl;
            prog.SourceFs = fragmentGlsl;
        }   // [malleus-perf] PipelinePrecache records them
        return prog;
    }

    /// <summary>[malleus-memdiet] Keep each program's translated sources after its modules exist (<c>BDV_PROGRAM_KEEP_SOURCE=1</c>:
    /// as before — A/B; nothing reads them).</summary>
    public static bool KeepSource = Environment.GetEnvironmentVariable("BDV_PROGRAM_KEEP_SOURCE") == "1";
    // [malleus-memdiet] diagnostics (BDV_MEM_CENSUS): live programs, their pipelines, and which have not been bound lately
    private static readonly bool MemCensusOn = Environment.GetEnvironmentVariable("BDV_MEM_CENSUS") is { Length: > 0 };
    private static readonly List<WeakReference<GpuGlslProgram>> _live = new();
    private bool _disposed;
    /// <summary>[malleus-memdiet] Live programs and pipelines (with <c>BDV_MEM_CENSUS</c>): all, and those not bound in the last
    /// <paramref name="idleFrames"/> frames (or never), with the idle ones that hold the most pipelines.</summary>
    public static string CensusReport(int idleFrames = 600, int top = 12)
    {
        if (!MemCensusOn)
            return "programs: (BDV_MEM_CENSUS off at start)";
        var progs = new List<GpuGlslProgram>();
        lock (_live)
        {
            _live.RemoveAll(w => !w.TryGetTarget(out var p) || p._disposed);
            foreach (var w in _live)
            if (w.TryGetTarget(out var p))
                progs.Add(p);
        }
        long now = 0;
        foreach (var p in progs)
            now = Math.Max(now, p._uploadedFrame);
        int pipes = 0, idle = 0, idlePipes = 0, never = 0;
        var idleList = new List<(int Pipes, string Name, long Last)>();
        foreach (var p in progs)
        {
            int n = p._pipelines.Count;   // (a racy read of a count: diagnostics)
            pipes += n;
            if (p._uploadedFrame < 0)
                never++;
            if (p._uploadedFrame < now - idleFrames)
            {
                idle++;
                idlePipes += n;
                idleList.Add((n, p.Name, p._uploadedFrame));
            }
        }
        var sb = new System.Text.StringBuilder($"programs: {progs.Count} live with {pipes} pipelines · not bound in the last {idleFrames} frames: {idle} ({never} never) with {idlePipes} pipelines");
        foreach (var (n, name, last) in idleList.OrderByDescending(x => x.Pipes).Take(top))
            sb.Append($"\n  idle {n,3} pipelines  {name} (last bound frame {last}, now {now})");
        return sb.ToString();
    }

    // [malleus-perf] PipelinePrecache: the default-options sources this program was made from, its key, its device
    internal string? SourceVs, SourceFs, PrecacheKey;
    internal GpuDevice Device => _d;

    private bool? _pointSprites;
    /// <summary>[wave 2] The vertex stage writes gl_PointSize: GL_POINTS draw as quads sized by the uniform
    /// <c>bdv_pointViewport</c> (GlslTranslator's point sprites; RhiGl sets it per draw).</summary>
    public bool PointSprites => _pointSprites ??= Source.Issues.Any(i => i.Code == "point-sprite");

    // ── uniforms ──

    /// <summary>A resolved uniform (GL's location): block, byte offset and type of one element (arrays: element i).</summary>
    public readonly struct UniformHandle
    {
        public readonly int Block, Offset, Kind;   // Kind: -1 missing, 0 sampler, 1 scalar/vector, 2 mat4, 3 mat3, 4 mat2, 5 buffer texture
        public readonly int Texture;
        public readonly GlslBaseType Base;
        /// <summary>[wave 2] Bytes between array elements (0 = not an array), elements from this one to the array's end (1 when
        /// not an array), components of one element (vector size / matrix rows).</summary>
        public readonly int Stride, Count, Components;
        public bool Valid => Kind >= 0;
        /// <summary>A value in a uniform block (not a sampler / buffer texture).</summary>
        public bool IsValue => Kind >= 1 && Kind <= 4;
        public UniformHandle(int block, int offset, int kind, GlslBaseType b, int texture = -1, int stride = 0, int count = 1, int components = 4)
        {
            Block = block;
            Offset = offset;
            Kind = kind;
            Base = b;
            Texture = texture;
            Stride = stride;
            Count = count;
            Components = components;
        }
        public static readonly UniformHandle None = new(-1, 0, -1, GlslBaseType.Float);
    }

    /// <summary>Resolve <paramref name="name"/> (<c>u_color</c>, <c>u_lightVec[3]</c>, <c>lights[1].color</c>). Missing
    /// uniforms resolve to an invalid handle and setting them is a no-op (GL's location -1).</summary>
    public UniformHandle Handle(string name)
    {
        if (_handles.TryGetValue(name, out var h))
            return h;
        h = Resolve(name);
        _handles[name] = h;
        return h;
    }

    private UniformHandle Resolve(string name)
    {
        if (_texIndex.TryGetValue(name, out int ti))
            return new UniformHandle(-1, 0, 0, GlslBaseType.Int, ti);
        if (_storageIndex.TryGetValue(name, out int si))
            return new UniformHandle(-1, 0, 5, GlslBaseType.Int, si);
        string baseName = name;
        int index = 0;
        // "name[3]" at the end → element 3 of an array field (struct paths are stored flattened, so try the full name first)
        var blocks = Layout.Blocks;
        for (int b = 0; b < blocks.Count; b++)
            if (blocks[b].Find(name) is { } f)
                return Make(b, f, 0);
        if (name.EndsWith(']'))
        {
            int open = name.LastIndexOf('[');
            if (open > 0 && int.TryParse(name.AsSpan(open + 1, name.Length - open - 2), out index))
                baseName = name[..open];
            for (int b = 0; b < blocks.Count; b++)
                if (blocks[b].Find(baseName) is { } f && f.ArrayLength > index)
                    return Make(b, f, index);
            if (_texIndex.TryGetValue(baseName + "[" + index + "]", out ti))
                return new UniformHandle(-1, 0, 0, GlslBaseType.Int, ti);
        }
        // "u_joints" for element 0 of an array
        return UniformHandle.None;
    }

    private static UniformHandle Make(int block, UniformField f, int index)
    {
        int kind = f.Columns switch
        {
            4 => 2,
            3 => 3,
            2 => 4,
            _ => 1
        };
        bool arr = f.ArrayLength > 0;
        return new UniformHandle(block, f.Offset + index * (arr ? f.ArrayStride : 0), kind, f.BaseType,
                                 stride: arr ? f.ArrayStride : 0, count: arr ? f.ArrayLength - index : 1, components: f.Components);
    }

    /// <summary>[wave 2] GL's <c>glUniform{1,2,3,4}fv(loc, count, v)</c>: <paramref name="count"/> elements of
    /// <paramref name="components"/> floats from <paramref name="v"/> into the array that starts at <paramref name="h"/> (a
    /// plain uniform takes element 0). Integer / bool uniforms receive the values converted, as GL's <c>glUniform1i</c>
    /// would have been called. Extra elements past the array's end are ignored (GL clamps the count too).</summary>
    public unsafe void SetUniformFloats(in UniformHandle h, float* v, int components, int count)
    {
        if (!h.IsValue || count <= 0)
            return;
        if (h.Kind != 1)
        {
            SetUniformMatrices(h, v, h.Kind == 2 ? 4 : h.Kind == 3 ? 3 : 2, count * components / (h.Kind == 2 ? 16 : h.Kind == 3 ? 9 : 4));
            return;
        }
        int n = Math.Min(count, h.Count);
        int stride = h.Stride > 0 ? h.Stride : 16;
        int comps = Math.Min(components, h.Components);
        var blk = _blocks[h.Block];
        bool isInt = h.Base is GlslBaseType.Int or GlslBaseType.UInt or GlslBaseType.Bool;
        bool changed = false;
        for (int e = 0; e < n; e++)
        {
            int off = h.Offset + e * stride;
            if (off + comps * 4 > blk.Length)
                break;
            fixed (byte* bp = &blk[off])
            {
                var dst = (int*)bp;
                for (int c = 0; c < comps; c++)
                {
                    float x = v[e * components + c];
                    int bits = isInt ? (int)x : BitConverter.SingleToInt32Bits(x);
                    if (dst[c] != bits || (!isInt && float.IsNaN(x)))
                    {
                        dst[c] = bits;
                        changed = true;
                    }
                }
            }
        }
        if (changed)
            _dirty[h.Block] = true;
    }

    /// <summary>[wave 2] GL's <c>glUniform{1,2,3,4}iv</c> (ints; float uniforms receive them converted).</summary>
    public unsafe void SetUniformInts(in UniformHandle h, int* v, int components, int count)
    {
        if (!h.Valid || count <= 0)
            return;
        if (h.Kind is 0 or 5)
        {
            SetUniform(h, v[0]);
            return;
        }   // a sampler: its unit
        if (!h.IsValue)
            return;
        int n = Math.Min(count, h.Count);
        int stride = h.Stride > 0 ? h.Stride : 16;
        int comps = Math.Min(components, h.Components);
        var blk = _blocks[h.Block];
        bool isFloat = h.Base == GlslBaseType.Float;
        bool changed = false;
        for (int e = 0; e < n; e++)
        {
            int off = h.Offset + e * stride;
            if (off + comps * 4 > blk.Length)
                break;
            fixed (byte* bp = &blk[off])
            {
                var dst = (int*)bp;
                for (int c = 0; c < comps; c++)
                {
                    int x = v[e * components + c];
                    int bits = isFloat ? BitConverter.SingleToInt32Bits(x) : x;
                    if (dst[c] != bits)
                    {
                        dst[c] = bits;
                        changed = true;
                    }
                }
            }
        }
        if (changed)
            _dirty[h.Block] = true;
    }

    /// <summary>[wave 2] GL's <c>glUniformMatrix{2,3,4}fv(loc, count, false, v)</c>: <paramref name="count"/> column-major
    /// matrices of <paramref name="columns"/>² floats (mat3 = 9 floats each, written as three std140 vec4 columns).</summary>
    public unsafe void SetUniformMatrices(in UniformHandle h, float* v, int columns, int count)
    {
        if (!h.IsValue || count <= 0)
            return;
        int n = Math.Min(count, h.Count);
        int cols = h.Kind == 2 ? 4 : h.Kind == 3 ? 3 : h.Kind == 4 ? 2 : 1;
        int rows = Math.Min(columns, h.Components);
        int elemFloats = columns * columns;
        int stride = h.Stride > 0 ? h.Stride : cols * 16;
        var blk = _blocks[h.Block];
        bool changed = false;
        for (int e = 0; e < n; e++)
        {
            int baseOff = h.Offset + e * stride;
            for (int c = 0; c < Math.Min(cols, columns); c++)
            {
                int off = baseOff + c * 16;
                if (off + rows * 4 > blk.Length)
                    break;
                fixed (byte* bp = &blk[off])
                {
                    var dst = (int*)bp;
                    for (int r = 0; r < rows; r++)
                    {
                        int bits = BitConverter.SingleToInt32Bits(v[e * elemFloats + c * columns + r]);
                        if (dst[r] != bits)
                        {
                            dst[r] = bits;
                            changed = true;
                        }
                    }
                }
            }
        }
        if (changed)
            _dirty[h.Block] = true;
    }

    /// <summary>[wave 2] The program's uniforms as GL's active-uniform list would name them: block fields (arrays as
    /// <c>name[0]</c> with their length), samplers and buffer textures. Includes declared uniforms GL's linker would have
    /// dropped as unused.</summary>
    public IEnumerable<(string Name, string GlslType, int Size)> ActiveUniforms()
    {
        foreach (var b in Layout.Blocks)
        {
            if (b.UserDeclared)
                continue;
            foreach (var f in b.Fields)
                yield return (f.ArrayLength > 0 ? f.Name + "[0]" : f.Name, f.GlslType, Math.Max(1, f.ArrayLength));
        }
        foreach (var t in Layout.Textures)
            yield return (t.Name, t.GlslType, 1);
        foreach (var s in Layout.StorageBuffers)
            yield return (s.Name, s.GlslType, 1);
    }

    private Span<byte> At(in UniformHandle h, int size)
    {
        _dirty[h.Block] = true;
        return _blocks[h.Block].AsSpan(h.Offset, size);
    }

    /// <summary>[phase B] Write a value; the block becomes dirty (re-sent, its group re-bound) only when the bytes change — the
    /// engine re-sets a material's uniforms every draw, and unchanged material groups then stay bound.</summary>
    private void Put<T>(in UniformHandle h, T v) where T : unmanaged
    {
        var dst = _blocks[h.Block].AsSpan(h.Offset, Unsafe.SizeOf<T>());
        // [webgpu] wave 2 2d: EqualityComparer (IEquatable<T>.Equals, same semantics) — T.Equals(object) boxed v on every write
        if (EqualityComparer<T>.Default.Equals(MemoryMarshal.Read<T>(dst), v) && !IsNaN(v))
            return;
        MemoryMarshal.Write(dst, v);
        _dirty[h.Block] = true;
    }
    private static bool IsNaN<T>(T v) => v is float f && float.IsNaN(f);

    public void SetUniform(string name, int v) => SetUniform(Handle(name), v);
    public void SetUniform(string name, float v) => SetUniform(Handle(name), v);
    public void SetUniform(string name, bool v) => SetUniform(Handle(name), v ? 1 : 0);
    public void SetUniform(string name, Vector2 v) => SetUniform(Handle(name), v);
    public void SetUniform(string name, Vector3 v) => SetUniform(Handle(name), v);
    public void SetUniform(string name, Vector4 v) => SetUniform(Handle(name), v);
    public void SetUniform(string name, in Matrix4x4 m) => SetUniform(Handle(name), m);

    public void SetUniform(in UniformHandle h, int v)
    {
        if (!h.Valid)
            return;
        if (h.Kind == 0)
        {
            if (_texUnit[h.Texture] != v)
            {
                _texUnit[h.Texture] = v;
                _texState++;
            }
            return;
        }   // sampler = texture unit, as in GL
        if (h.Kind == 5)
        {
            if (_storageUnit[h.Texture] != v)
            {
                _storageUnit[h.Texture] = v;
                _storageState++;
            }
            return;
        }   // buffer texture unit
        if (h.Base == GlslBaseType.Float)
            Put(h, (float)v);
        else
            Put(h, v);
    }

    public void SetUniform(in UniformHandle h, float v)
    {
        if (!h.IsValue)
            return;
        if (h.Base is GlslBaseType.Int or GlslBaseType.UInt or GlslBaseType.Bool)
            Put(h, (int)v);
        else
            Put(h, v);
    }

    public void SetUniform(in UniformHandle h, Vector2 v)
    {
        if (h.IsValue)
            Put(h, v);
    }
    public void SetUniform(in UniformHandle h, Vector3 v)
    {
        if (h.IsValue)
            Put(h, v);
    }
    public void SetUniform(in UniformHandle h, Vector4 v)
    {
        if (h.IsValue)
            Put(h, v);
    }

    public void SetUniform(in UniformHandle h, in Matrix4x4 m)
    {
        if (!h.IsValue)
            return;
        // System.Numerics row-major == GLSL column-major bytes (see Shader.SetUniform).
        if (h.Kind == 2)
        {
            Put(h, m);
            return;
        }
        // mat3 in std140: three columns padded to vec4 (the upper-left 3x3).
        var s = At(h, 48);
        MemoryMarshal.Write(s, new Vector4(m.M11, m.M12, m.M13, 0));
        MemoryMarshal.Write(s[16..], new Vector4(m.M21, m.M22, m.M23, 0));
        MemoryMarshal.Write(s[32..], new Vector4(m.M31, m.M32, m.M33, 0));
    }

    void IUniformTarget.SetUniform(string name, Matrix4x4 m) => SetUniform(Handle(name), m);

    /// <summary><c>mat4 name[N]</c> in one call (joint palettes).</summary>
    public void SetUniformArray(string firstElementName, Matrix4x4[] values, int count)
    {
        var h = Handle(firstElementName);
        if (!h.Valid)
            return;
        var f = FieldOf(firstElementName);
        int stride = f?.ArrayStride ?? 64;
        var dst = _blocks[h.Block];
        int n = Math.Min(count, f?.ArrayLength ?? count);
        for (int i = 0; i < n; i++)
            MemoryMarshal.Write(dst.AsSpan(h.Offset + i * stride, 64), values[i]);
        _dirty[h.Block] = true;
    }

    /// <summary>[malleus-people] <c>vec4 name[N]</c> in one call (palettes, morph weights): std140 element stride from the layout.</summary>
    public void SetUniformArray(string firstElementName, Vector4[] values, int count)
    {
        var h = Handle(firstElementName);
        if (!h.Valid)
            return;
        var f = FieldOf(firstElementName);
        int stride = f?.ArrayStride ?? 16;
        var dst = _blocks[h.Block];
        int n = Math.Min(Math.Min(count, values.Length), f?.ArrayLength ?? count);
        for (int i = 0; i < n; i++)
            MemoryMarshal.Write(dst.AsSpan(h.Offset + i * stride, 16), values[i]);
        _dirty[h.Block] = true;
    }

    private Dictionary<string, UniformField?>? _arrayFields;   // [malleus-people] per element-0 name: no substring per draw
    private UniformField? FieldOf(string name)
    {
        _arrayFields ??= new(StringComparer.Ordinal);
        if (_arrayFields.TryGetValue(name, out var cached))
            return cached;
        string b = name.EndsWith(']') ? name[..name.LastIndexOf('[')] : name;
        UniformField? found = null;
        foreach (var bl in Layout.Blocks)
        if (bl.Find(b) is { } f)
        {
            found = f;
            break;
        }
        _arrayFields[name] = found;
        return found;
    }

    private static void WriteDefault(byte[] block, UniformField f, double[] def)
    {
        // [wave 3 perf] arrays too (GlslTranslateOptions.ConstArraysAsUniforms): element e at Offset + e × ArrayStride
        int per = Math.Max(1, f.Components) * Math.Max(1, f.Columns);
        int elems = Math.Max(1, f.ArrayLength);
        for (int i = 0; i < def.Length && i < per * elems; i++)
        {
            int e = i / per, k = i % per;
            int col = k / Math.Max(1, f.Components), row = k % Math.Max(1, f.Components);
            int off = f.Offset + e * f.ArrayStride + col * (f.Columns > 1 ? f.MatrixStride : 0) + row * 4;
            if (off + 4 > block.Length)
                break;
            if (f.BaseType == GlslBaseType.Float)
                MemoryMarshal.Write(block.AsSpan(off), (float)def[i]);
            else
                MemoryMarshal.Write(block.AsSpan(off), (int)def[i]);
        }
    }

    // ── textures ──

    /// <summary>Bind a texture + sampler to a sampler uniform directly (instead of through a GL unit).</summary>
    public void SetTexture(string samplerName, GpuTextureView view, GpuSampler sampler)
    {
        if (!_texIndex.TryGetValue(samplerName, out int i))
            return;
        _direct[i] = (view, sampler);
        _texUnit[i] = -1;
        _texState++;
    }

    private uint _inputMask;
    private bool _inputMaskSet;
    /// <summary>[wave 3 perf] Bit l set for every vertex input location the program reads.</summary>
    public uint InputMask
    {
        get
        {
            if (_inputMaskSet)
                return _inputMask;
            uint m = 0;
            foreach (var vi in Layout.VertexInputs)
            for (int l = 0; l < Math.Max(1, vi.Locations); l++)
            if ((uint)(vi.Location + l) < 32)
                m |= 1u << (vi.Location + l);
            _inputMask = m;
            _inputMaskSet = true;
            return m;
        }
    }

    private uint _unitMask;
    private int _unitMaskTex = -1, _unitMaskStorage = -1;
    /// <summary>[wave 3 perf] Bit u set when the program samples GL texture unit u (its samplers' units, and the units its
    /// buffer textures read when no buffer was bound to them directly).</summary>
    public uint UnitMask
    {
        get
        {
            if (_unitMaskTex == _texState && _unitMaskStorage == _storageState)
                return _unitMask;
            uint m = 0;
            foreach (int u in _texUnit)
            if ((uint)u < 32)
                m |= 1u << u;
            for (int i = 0; i < _storageUnit.Length; i++)
            if (_storage[i].buffer == null && (uint)_storageUnit[i] < 32)
                m |= 1u << _storageUnit[i];
            _unitMask = m;
            _unitMaskTex = _texState;
            _unitMaskStorage = _storageState;
            return m;
        }
    }

    private int _texGroupsMade;
    private void PurgeDeadGroups()
    {
        List<TexKey>? dead = null;
        foreach (var (k, g) in _texGroups)
        if (k.AnyDisposed)
            (dead ??= new()).Add(k);
        if (dead == null)
            return;
        foreach (var k in dead)
        {
            var g = _texGroups[k];
            _texGroups.Remove(k);
            if (ReferenceEquals(g, _lastTexGroup))
                _lastTexGroup = null;
            g.Dispose();
        }
    }

    private readonly struct TexKey : IEquatable<TexKey>
    {
        public bool AnyDisposed
        {
            get
            {
                foreach (var o in _items)
                if (o is GpuObject { IsDisposed: true })
                    return true;
                return false;
            }
        }
        private readonly object[] _items;
        private readonly int _hash;
        public TexKey(object[] items)
        {
            _items = items;
            var h = new HashCode();
            foreach (var o in items)
                h.Add(RuntimeHelpers.GetHashCode(o));
            _hash = h.ToHashCode();
        }
        public bool Equals(TexKey o)
        {
            if (o._items.Length != _items.Length)
                return false;
            for (int i = 0; i < _items.Length; i++)
            if (!ReferenceEquals(_items[i], o._items[i]))
                return false;
            return true;
        }
        public override bool Equals(object? obj) => obj is TexKey k && Equals(k);
        public override int GetHashCode() => _hash;
    }

    // ── buffer textures ──

    /// <summary>Bind <paramref name="buffer"/> to the buffer texture (<c>samplerBuffer</c>) <paramref name="name"/>: on WebGPU
    /// a read-only storage buffer (usage <see cref="BufferUsage.Storage"/>) holding 16-byte texels (vec4 / ivec4 / uvec4,
    /// element i at <paramref name="offset"/> + 16 i; the offset must respect <c>MinStorageBufferOffsetAlignment</c>); on the
    /// GL backend the same buffer read as an RGBA32F/I/UI buffer texture, whole (GL 4.1 has no glTexBufferRange: offset
    /// must be 0). <paramref name="size"/> 0 = to the end. Unknown names are ignored (GL's location -1). An unset buffer
    /// texture reads a small zero buffer. (<c>SetUniform(name, unit)</c> on a buffer texture is a no-op: its GL unit is
    /// fixed by the layout, <see cref="StorageBufferBindingInfo.GlTextureUnit"/>.)</summary>
    public void SetStorageBuffer(string name, GpuBuffer buffer, ulong offset = 0, ulong size = 0)
    {
        if (!_storageIndex.TryGetValue(name, out int i))
            return;
        if (offset != 0 && _d.Backend == GraphicsBackend.Gl)
            throw new ArgumentException($"{Name}: buffer texture {name} bound at offset {offset}: GL 4.1 buffer textures start at 0", nameof(offset));
        if (size == 0)
            size = buffer.Size - offset;
        if (ReferenceEquals(_storage[i].buffer, buffer) && _storage[i].offset == offset && _storage[i].size == size)
            return;
        _storage[i] = (buffer, offset, size);
        _storageState++;
    }

    private (GpuBuffer, ulong, ulong)[]? _storageScratch;   // [malleus-people]
    private GpuBindGroup StorageGroup(GpuTextureUnits? units)
    {
        if (_lastStorageGroup != null && _storageState == _lastStorageState && ReferenceEquals(units, _lastSUnits) && (units?.Version ?? 0) == _lastSUnitsVersion)
            return _lastStorageGroup;
        _lastStorageState = _storageState;
        _lastSUnits = units;
        _lastSUnitsVersion = units?.Version ?? 0;
        // [malleus-people] the lookup key is built in a reused scratch array (a skinned crowd re-binds its palette slice per
        // draw: one array per draw was the bulk of the frame's garbage); only a new group's key gets its own copy
        var items = _storageScratch ??= new (GpuBuffer, ulong, ulong)[_storage.Length];
        for (int i = 0; i < items.Length; i++)
        {
            var (b, off, size) = _storage[i];
            if (b == null && units?.GetBuffer(_storageUnit[i]) is { buffer: { } ub } u)
                (b, off, size) = (ub, u.offset, u.size);
            items[i] = b != null ? (b, off, size == 0 ? b.Size - off : size) : (FallbackStorage(_d), 0, 256);
        }
        if (_storageGroups.TryGetValue(new StorageKey(items), out var g))
            return _lastStorageGroup = g;
        items = ((GpuBuffer, ulong, ulong)[])items.Clone();
        var key = new StorageKey(items);
        var es = new BindGroupEntry[items.Length];
        for (int i = 0; i < items.Length; i++)
            es[i] = BindGroupEntry.Buf(Layout.StorageBuffers[i].Binding, items[i].Item1, items[i].Item2, items[i].Item3);
        g = _d.CreateBindGroup(new BindGroupDesc { Layout = StorageLayout!, Entries = es, Label = Name + ".storage" });
        if (_storageGroups.Count > 1024)
        {
            foreach (var old in _storageGroups.Values)
                old.Dispose();
            _storageGroups.Clear();
        }
        _storageGroups[key] = g;
        return _lastStorageGroup = g;
    }

    /// <summary>(buffer by reference, offset, size) per storage binding.</summary>
    private readonly struct StorageKey : IEquatable<StorageKey>
    {
        private readonly (GpuBuffer B, ulong O, ulong S)[] _items;
        private readonly int _hash;
        public StorageKey((GpuBuffer, ulong, ulong)[] items)
        {
            _items = items;
            var h = new HashCode();
            foreach (var (b, o, s) in items)
            {
                h.Add(RuntimeHelpers.GetHashCode(b));
                h.Add(o);
                h.Add(s);
            }
            _hash = h.ToHashCode();
        }
        public bool Equals(StorageKey k)
        {
            if (k._items.Length != _items.Length)
                return false;
            for (int i = 0; i < _items.Length; i++)
                if (!ReferenceEquals(_items[i].B, k._items[i].B) || _items[i].O != k._items[i].O || _items[i].S != k._items[i].S)
                    return false;
            return true;
        }
        public override bool Equals(object? obj) => obj is StorageKey k && Equals(k);
        public override int GetHashCode() => _hash;
    }

    private static readonly Dictionary<GpuDevice, GpuBuffer> FallbackStorages = new();

    /// <summary>256 zero bytes (16 texels) for buffer textures nothing was bound to.</summary>
    private static GpuBuffer FallbackStorage(GpuDevice d)
    {
        lock (FallbackStorages)
        {
            if (FallbackStorages.TryGetValue(d, out var b) && !b.IsDisposed)
                return b;
            b = d.CreateBuffer(new BufferDesc(256, BufferUsage.Storage | BufferUsage.CopyDst, "glsl.storage.fallback"));
            d.WriteBuffer<byte>(b, 0, new byte[256]);
            FallbackStorages[d] = b;
            return b;
        }
    }

    // ── pipelines ──

    /// <summary>The fixed-function state a draw needs; pipelines are created on first use per distinct state.</summary>
    public struct PipelineState
    {
        public VertexBufferLayout[] Buffers;
        public GpuFormat[] ColorFormats;
        public GpuFormat DepthFormat;
        public GpuBlendState? Blend;
        public CullMode Cull;
        public FrontFace FrontFace;
        public bool DepthWrite;
        public CompareFunction DepthCompare;
        public PrimitiveTopology Topology;
        /// <summary>[wave 2] Index format of an indexed strip draw (null otherwise): part of the pipeline on WebGPU.</summary>
        public IndexFormat? StripIndexFormat;
        public int DepthBias;
        public float DepthBiasSlope;
        /// <summary>Colour write mask bits (0 = all).</summary>
        public int WriteMask;
        public string BuffersKey;   // identity of Buffers (callers reuse the same layout object per mesh format)
        // ── [wave 3] device completeness ──
        /// <summary>The stencil test (both faces alike, as GL's StencilFunc / StencilOp set them); <see cref="StencilKey"/> 0 = off.
        /// Packed by the caller: it identifies <see cref="StencilFace"/> + masks in the pipeline cache.</summary>
        public int StencilKey;
        public StencilFaceState StencilFace;
        public uint StencilReadMask, StencilWriteMask;
        /// <summary>Samples of the target's attachments (0/1 = single-sampled).</summary>
        public int SampleCount;
        public GpuPolygonMode PolygonMode;
        /// <summary>Alpha to coverage (multisampled targets only).</summary>
        public bool AlphaToCoverage;
    }

    private PipeKey KeyOf(in PipelineState s)
    {
        int blendKey = s.Blend is { } b ? 1 + ((int)b.Color.Src | (int)b.Color.Dst << 4 | (int)b.Color.Op << 8 | (int)b.Alpha.Src << 12 | (int)b.Alpha.Dst << 16 | (int)b.Alpha.Op << 20) : 0;
        int fmts = 0;
        foreach (var f in s.ColorFormats)
            fmts = fmts * 31 + (int)f + 1;
        return new PipeKey(s.BuffersKey, fmts, s.ColorFormats.Length, s.DepthFormat, blendKey, s.Cull, s.FrontFace, s.DepthWrite, s.DepthCompare, s.Topology, s.DepthBias, s.DepthBiasSlope, s.WriteMask, s.StripIndexFormat is { } sf ? (int)sf + 1 : 0,
                           s.StencilKey, Math.Max(1, s.SampleCount) | (s.AlphaToCoverage && s.SampleCount > 1 ? 1 << 16 : 0), s.PolygonMode);
    }

    public GpuRenderPipeline Pipeline(in PipelineState s) => Pipeline(s, record: true);

    /// <summary><paramref name="record"/>: a newly created pipeline is recorded for the next run's precache (PipelinePrecache).</summary>
    public GpuRenderPipeline Pipeline(in PipelineState s, bool record)
    {
        var key = KeyOf(s);
        if (_pipelines.TryGetValue(key, out var p))
            return p;
        if (_creating != null && _creating.TryGetValue(key, out var c))
        {   // [malleus-perf] being created on a worker: wait for it (a synchronous caller needs it now)
            p = c.Task.Result;
            _creating.Remove(key);
            Interlocked.Decrement(ref _pendingPipelines);
            _pipelines[key] = p;
            _missingSlots[p] = c.Missing;
            States.Add(s);   // [wyrdmark-perf-render] States
            return p;
        }
        var desc = Describe(s, out int missing);
        long pt0 = System.Diagnostics.Stopwatch.GetTimestamp();   // [wave 3 perf] pipeline creation cost (startup)
        p = _d.CreateRenderPipeline(desc);
        PipelineStats.Add(System.Diagnostics.Stopwatch.GetElapsedTime(pt0).TotalMilliseconds, background: !record);   // [malleus-perf] (the precache thread)
        _pipelines[key] = p;
        States.Add(s);   // [wyrdmark-perf-render] States
        _missingSlots[p] = missing;
        if (record)
            PipelinePrecache.Record(this, s);   // [malleus-perf]
        return p;
    }

    // ── [malleus-perf] asynchronous pipeline creation (RhiGl.AsyncPipelines: loading screens) ──
    private Dictionary<PipeKey, (Task<GpuRenderPipeline> Task, int Missing)>? _creating;
    private static int _pendingPipelines;
    /// <summary>[malleus-perf] Pipelines being created on worker threads (every program).</summary>
    public static int PendingPipelines => Volatile.Read(ref _pendingPipelines);

    /// <summary>[malleus-perf] The pipeline for <paramref name="s"/> when it exists; otherwise starts creating it on a worker
    /// thread (in parallel with every other pending one: Metal compiles them in its compiler service) and returns null —
    /// the caller skips the draw. Main thread only (the program's tables are not shared with the workers).</summary>
    public GpuRenderPipeline? TryPipeline(in PipelineState s)
    {
        var key = KeyOf(s);
        if (_pipelines.TryGetValue(key, out var p))
            return p;
        if (_creating != null && _creating.TryGetValue(key, out var c))
        {
            if (!c.Task.IsCompleted)
                return null;
            _creating.Remove(key);
            Interlocked.Decrement(ref _pendingPipelines);
            if (c.Task.IsFaulted)
                return Pipeline(s);   // create it here: the error is reported as usual
            p = c.Task.Result;
            _pipelines[key] = p;
            _missingSlots[p] = c.Missing;
            States.Add(s);   // [wyrdmark-perf-render] States
            return p;
        }
        var desc = Describe(s, out int missing);
        var d = _d;
        var task = ThreadQos.Run(() =>
        {
            long pt0 = System.Diagnostics.Stopwatch.GetTimestamp();
            var r = d.CreateRenderPipeline(desc);
            PipelineStats.Add(System.Diagnostics.Stopwatch.GetElapsedTime(pt0).TotalMilliseconds, background: true);
            return r;
        }, QosClass.UserInitiated);
        (_creating ??= new())[key] = (task, missing);
        Interlocked.Increment(ref _pendingPipelines);
        return null;
    }

    /// <summary>The pipeline descriptor for <paramref name="s"/> (and how many constant vertex slots it adds).</summary>
    private RenderPipelineDesc Describe(in PipelineState s, out int missingSlots)
    {        // Inputs the mesh's buffers don't feed get a constant stride-0 slot each (GL generic attributes).
        var provided = new HashSet<int>();
        foreach (var vb in s.Buffers)
        foreach (var a in vb.Attributes)
            provided.Add(a.Location);
        var buffers = new List<VertexBufferLayout>(s.Buffers);
        // [phase B] every input the mesh doesn't feed reads one stride-0 slot (WebGPU has 8 vertex buffers: one slot per
        // missing input ran out with custom attributes). Defaults buffer: [white f32][0,0,0,1 f32][0,0,0,1 i32][0,0,0,1 u32].
        var consts = new List<VertexAttribute>();
        foreach (var vi in Layout.VertexInputs)
            for (int l = 0; l < vi.Locations; l++)
            {
                if (provided.Contains(vi.Location + l))
                    continue;
                var fmt = vi.BaseType switch
                {
                    GlslBaseType.Int => VertexFormat.Sint32x4,
                    GlslBaseType.UInt or GlslBaseType.Bool => VertexFormat.Uint32x4,
                    _ => VertexFormat.Float32x4,
                };
                if (vi.Components < 4 && vi.BaseType == GlslBaseType.Float)
                    fmt = vi.Components switch
                    {
                        1 => VertexFormat.Float32,
                        2 => VertexFormat.Float32x2,
                        3 => VertexFormat.Float32x3,
                        _ => fmt
                    };
                int constOffset = vi.BaseType switch
                {
                    GlslBaseType.Int => 32,
                    GlslBaseType.UInt or GlslBaseType.Bool => 48,
                    _ => IsColorInput(vi.Name) ? 0 : 16
                };
                consts.Add(new VertexAttribute(vi.Location + l, fmt, constOffset));
            }
        if (consts.Count > 0)
            buffers.Add(new VertexBufferLayout { Stride = 0, StepMode = VertexStepMode.Instance, Attributes = consts.ToArray() });
        var targets = new ColorTargetState[s.ColorFormats.Length];
        for (int i = 0; i < targets.Length; i++)
        {
            // [mrt] WebGPU requires a colour target the fragment stage has no output for to take no writes (0x10 = exact mask
            // 0); the attachment keeps its contents, as WebGL 2 on ANGLE leaves a draw buffer the program doesn't write
            int mask = i > 0 && !WritesLocation(i) ? 0x10 : s.WriteMask == 0 ? 0xF : s.WriteMask;
            targets[i] = new ColorTargetState(s.ColorFormats[i], s.Blend) { WriteMask = mask };
        }
        missingSlots = buffers.Count - s.Buffers.Length;
        return new RenderPipelineDesc
        {
            // [wyrdmark-gpuprof] a depth-only pipeline whose fragment stage has no effect (no outputs, no discard, no depth or
            // storage writes — DepthShader.SolidFrag) gets none: Metal's depth-only path (no fragment function: the tile
            // GPU rasterises depth and never launches a fragment thread); the depth written is the rasterised depth either way
            Layout = PipelineLayout,
            Vertex = Vertex,
            Fragment = targets.Length == 0 && FragmentHasNoEffect && OmitDepthOnlyFragment && _d.Backend == GraphicsBackend.WebGpu ? null : Fragment,
            VertexBuffers = buffers.ToArray(),
            Topology = s.Topology,
            StripIndexFormat = s.StripIndexFormat,
            Cull = s.Cull,
            FrontFace = s.FrontFace,
            ColorTargets = targets,
            DepthStencil = s.DepthFormat == GpuFormat.Undefined ? null : new DepthStencilState(s.DepthFormat, s.DepthWrite, s.DepthCompare)
            {
                DepthBias = s.DepthBias,
                DepthBiasSlopeScale = s.DepthBiasSlope,
                StencilEnabled = s.StencilKey != 0,
                StencilFront = s.StencilFace,
                StencilBack = s.StencilFace,   // [wave 3]
                StencilReadMask = s.StencilKey != 0 ? s.StencilReadMask : 0xFF,
                StencilWriteMask = s.StencilKey != 0 ? s.StencilWriteMask : 0,
            },
            SampleCount = Math.Max(1, s.SampleCount),
            PolygonMode = s.PolygonMode,   // [wave 3]
            AlphaToCoverage = s.AlphaToCoverage && s.SampleCount > 1,
            Label = Name,
        };
    }
    private readonly Dictionary<GpuRenderPipeline, int> _missingSlots = new();

    /// <summary>[wyrdmark-gpuprof] The fragment stage can't change anything (no outputs, discard, depth, storage or image writes):
    /// depth-only pipelines omit it. <c>BDV_DEPTH_NOFRAG=0</c> keeps it (A/B).</summary>
    public bool FragmentHasNoEffect
    {
        get;
    }
    public static bool OmitDepthOnlyFragment = Environment.GetEnvironmentVariable("BDV_DEPTH_NOFRAG") != "0";
    private static bool NoEffectFragment(TranslatedProgram src)
    {
        if (src.Layout.FragmentOutputs.Count > 0)
            return false;
        string f = src.VulkanFragment.Length > 0 ? src.VulkanFragment : src.GlFragment;
        if (f.Length == 0)
            return false;
        foreach (var k in NoEffectBlockers)
        if (f.Contains(k, StringComparison.Ordinal))
            return false;
        return true;
    }
    private static readonly string[] NoEffectBlockers = { "discard", "gl_FragDepth", "imageStore", "imageAtomic", "atomic", "buffer ", "demote" };

    /// <summary>[mrt] Whether the fragment stage declares an output at colour location <paramref name="location"/>.</summary>
    private bool WritesLocation(int location)
    {
        foreach (var o in Layout.FragmentOutputs)
        if (location >= o.Location && location < o.Location + Math.Max(1, o.Locations))
            return true;
        return false;
    }

    private static bool IsColorInput(string n) => n.Contains("color", StringComparison.OrdinalIgnoreCase) || n.Contains("colour", StringComparison.OrdinalIgnoreCase);

    // ── binding ──

    /// <summary>Upload changed blocks to <paramref name="ring"/>, bind the groups that changed, and the constant vertex slots
    /// after the mesh's <paramref name="meshBufferCount"/> buffers. Call after SetPipeline and before the draw.
    /// <paramref name="bindEpoch"/>: a value the caller changes whenever bind groups set earlier may no longer be bound —
    /// a new pass, or another program drawn in between (its layouts differ). While it stays the same, only groups whose
    /// contents changed are re-bound (typically the object group per draw, the material group per material). -1 = bind
    /// everything (callers that don't track passes).</summary>
    public void Bind(GpuRenderCommands pass, GpuRenderPipeline pipeline, UniformRing ring, GpuTextureUnits? units, int meshBufferCount, long frame, long bindEpoch = -1,
                     VertexSlotCache? slots = null)
    {
        // Ring offsets die with the frame: the first bind of a frame re-sends every block.
        if (_uploadedFrame != frame)
        {
            Array.Fill(_dirty, true);
            _uploadedFrame = frame;
        }
        bool fresh = bindEpoch < 0 || bindEpoch != _boundEpoch || !ReferenceEquals(ring.Buffer, _boundRing);
        if (fresh)
        {
            _boundEpoch = bindEpoch;
            _boundRing = ring.Buffer;
            _boundMaterial = null;
            _boundStorage = null;
        }
        for (int i = 0; i < _blocks.Length; i++)
            if (_dirty[i])
            {
                _offsets[i] = ring.Push(_blocks[i]);
                _dirty[i] = false;
                _groupDirty[Layout.Blocks[i].Group] = true;
            }

        long q0 = RhiGl.AllocDraws ? GC.GetAllocatedBytesForCurrentThread() : 0;   // [wyrdmark-perf-render] BDV_ALLOC_DRAWS
        if (fresh || _groupDirty[0])
            BindBlocks(pass, ring, 0, FrameLayout);
        long q1 = RhiGl.AllocDraws ? GC.GetAllocatedBytesForCurrentThread() : 0;
        var mg = MaterialGroup(ring, units);
        if (RhiGl.AllocDraws)
        {
            DiagBlocks += q1 - q0;
            DiagMat += GC.GetAllocatedBytesForCurrentThread() - q1;
        }
        if (fresh || _groupDirty[1] || !ReferenceEquals(mg, _boundMaterial))
        {
            var idx = _groupBlocks[1];
            Span<uint> offs = stackalloc uint[idx.Length];
            for (int k = 0; k < idx.Length; k++)
                offs[k] = _offsets[idx[k]];
            pass.SetBindGroup(ProgramLayout.MaterialGroup, mg, offs);
            _boundMaterial = mg;
        }
        if (fresh || _groupDirty[2])
            BindBlocks(pass, ring, 2, ObjectLayout);
        _groupDirty[0] = _groupDirty[1] = _groupDirty[2] = false;
        if (StorageLayout != null)
        {
            var sg = StorageGroup(units);
            if (fresh || !ReferenceEquals(sg, _boundStorage))
            {
                pass.SetBindGroup(ProgramLayout.StorageGroup, sg);
                _boundStorage = sg;
            }
        }
        // constant attributes: the pipeline appended one stride-0 slot for the locations the mesh doesn't feed
        if (_missingSlots.TryGetValue(pipeline, out int missing) && missing > 0)
        {
            _defaults ??= MakeDefaults();
            for (int k = 0; k < missing; k++)
                if (slots != null)
                    slots.SetVertex(pass, meshBufferCount + k, _defaults, 0, 64);   // [wave 3 perf] skipped when bound
                else
                    pass.SetVertexBuffer(meshBufferCount + k, _defaults, 0, 64);
        }
    }

    /// <summary>[malleus-perf3] <see cref="DrawLog"/>: a hash of every uniform block's current bytes, and the material bind
    /// group last bound (diagnostics).</summary>
    internal ulong DiagUniformHash()
    {
        ulong h = 17;
        foreach (var b in _blocks)
            h = h * 0x100000001B3UL ^ GpuDupes.Hash(b);
        return h;
    }
    internal object? DiagMaterialGroup => _boundMaterial;

    /// <summary>Bind group <paramref name="g"/> (0 or 2): its blocks as dynamic-offset windows into the ring.</summary>
    private void BindBlocks(GpuRenderCommands pass, UniformRing ring, int g, GpuBindGroupLayout layout)
    {
        var idx = _groupBlocks[g];
        if (!_ringGroups.TryGetValue((ring.Buffer, g), out var bg))
        {
            var es = new BindGroupEntry[idx.Length];
            for (int k = 0; k < idx.Length; k++)
                es[k] = BindGroupEntry.Buf(Layout.Blocks[idx[k]].Binding, ring.Buffer, 0, (ulong)Layout.Blocks[idx[k]].Size);
            bg = _d.CreateBindGroup(new BindGroupDesc { Layout = layout, Entries = es, Label = Name + (g == 0 ? ".frame" : ".object") });
            _ringGroups[(ring.Buffer, g)] = bg;
        }
        Span<uint> offs = stackalloc uint[idx.Length];
        for (int k = 0; k < idx.Length; k++)
            offs[k] = _offsets[idx[k]];
        pass.SetBindGroup(g, bg, offs);
    }

    private GpuBuffer MakeDefaults()
    {
        var b = _d.CreateBuffer(new BufferDesc(64, BufferUsage.Vertex | BufferUsage.CopyDst, "glsl.defaults"));
        _d.WriteBuffer<float>(b, 0, new float[] { 1, 1, 1, 1, 0, 0, 0, 1 });
        _d.WriteBuffer<int>(b, 32, new int[] { 0, 0, 0, 1, 0, 0, 0, 1 });
        return b;
    }

    private GpuBindGroup? _lastTexGroup;
    private int _diagMisses;   // [wyrdmark-perf-render] (diagnostics)
    internal static long DiagBlocks, DiagMat;
    private object[]? _texKeyScratch;   // [webgpu] wave 2 2d: BuildMaterialGroup's reusable lookup key
    private GpuTextureUnits? _lastUnits;
    private int _lastUnitsVersion = -1, _texState, _lastTexState = -1;

    private GpuBuffer? _lastTexRing;

    /// <summary>Group 1: the material blocks (windows into <paramref name="ring"/>'s buffer) + the textures and samplers.</summary>
    private GpuBindGroup MaterialGroup(UniformRing ring, GpuTextureUnits? units)
    {
        if (_lastTexGroup != null && ReferenceEquals(units, _lastUnits) && (units?.Version ?? 0) == _lastUnitsVersion && _texState == _lastTexState
            && ReferenceEquals(ring.Buffer, _lastTexRing) && _lastAttachVersion == _attachVersion)
            return _lastTexGroup;
        _lastUnits = units;
        _lastUnitsVersion = units?.Version ?? 0;
        _lastTexState = _texState;
        _lastTexRing = ring.Buffer;
        _lastAttachVersion = _attachVersion;
        return _lastTexGroup = BuildMaterialGroup(ring.Buffer, units);
    }

    private GpuBindGroup BuildMaterialGroup(GpuBuffer ringBuffer, GpuTextureUnits? units)
    {
        int n = Layout.Textures.Count;
        var mb = _groupBlocks[ProgramLayout.MaterialGroup];
        // [webgpu] wave 2 2d: the lookup key's array is a scratch reused across lookups (a hit allocates nothing); a miss
        // hands it to the stored key
        var items = _texKeyScratch is { } sc && sc.Length == n * 2 + 1 ? sc : new object[n * 2 + 1];
        items[n * 2] = ringBuffer;
        for (int i = 0; i < n; i++)
        {
            GpuTextureView? v;
            GpuSampler? s;
            if (_texUnit[i] < 0)
                (v, s) = _direct[i];
            else
                (v, s) = units?.Get(_texUnit[i]) ?? (null, null);
            var t = Layout.Textures[i];
            if (v != null && !Compatible(v, t))
                v = null;
            if (v != null && IsAttached(v.Texture))
            {
                v = null;
                WarnFeedback(t);
            }
            v ??= GpuTextureUnits.Fallback(_d, t);
            if (t.SharedSampler != null)
                s = GpuTextureUnits.SharedSampler(_d, t.SampleKind == TextureSampleKind.Float);   // [integration]
            else
                s = s == null ? GpuTextureUnits.FallbackSampler(_d, t) : SamplerTwins.Adapt(_d, s, t);
            items[i * 2] = v;
            items[i * 2 + 1] = s;
        }
        var key = new TexKey(items);
        if (_texGroups.TryGetValue(key, out var g))
        {
            _texKeyScratch = items;
            return g;
        }
        _texKeyScratch = null;
        if (RhiGl.AllocDraws && ++_diagMisses % 50 == 1)   // [wyrdmark-perf-render] BDV_ALLOC_DRAWS (diagnostics): why a material group missed
        {
            var sb = new System.Text.StringBuilder($"[alloc-draws] {Name} material-group miss #{_diagMisses} (groups {_texGroups.Count}):");
            for (int i = 0; i < items.Length; i++)
                sb.Append(' ').Append(items[i] switch
                {
                    GpuTextureView tv => "view:" + tv.Texture.Label + "#" + RuntimeHelpers.GetHashCode(tv),
                    GpuSampler sm => "samp#" + RuntimeHelpers.GetHashCode(sm),
                    GpuBuffer bf => "buf:" + bf.Label + "#" + RuntimeHelpers.GetHashCode(bf),
                    _ => "?"
                });
            Console.WriteLine(sb.ToString());
        }
        var shared = Layout.SharedSamplers;
        var es = new BindGroupEntry[n + _ownSamplers + shared.Count + mb.Length];
        int q = 0;
        for (int i = 0; i < n; i++)
        {
            es[q++] = BindGroupEntry.Tex(Layout.Textures[i].TextureBinding, (GpuTextureView)items[i * 2]);
            if (Layout.Textures[i].SharedSampler == null)
                es[q++] = BindGroupEntry.Samp(Layout.Textures[i].SamplerBinding, (GpuSampler)items[i * 2 + 1]);
        }
        foreach (var si in shared)
            es[q++] = BindGroupEntry.Samp(si.Binding, GpuTextureUnits.SharedSampler(_d, si.Filtering));
        for (int k = 0; k < mb.Length; k++)
            es[q++] = BindGroupEntry.Buf(Layout.Blocks[mb[k]].Binding, ringBuffer, 0, (ulong)Layout.Blocks[mb[k]].Size);
        g = _d.CreateBindGroup(new BindGroupDesc { Layout = MaterialLayout, Entries = es, Label = Name + ".material" });
        // [phase B] groups over textures that were since disposed (resized targets, snapshots) would keep their GPU memory
        // alive: sweep them every 256 new groups
        if ((++_texGroupsMade & 255) == 0)
            PurgeDeadGroups();
        if (_texGroups.Count > 4096)
        {
            foreach (var old in _texGroups.Values)
                old.Dispose();
            _texGroups.Clear();
            _lastTexGroup = null;
        }
        _texGroups[key] = g;
        return g;
    }

    // ── feedback guard ───────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>The textures the open render pass draws into. GL (and WebGL) tolerate sampling a texture that is also an
    /// attachment of the bound framebuffer (a feedback loop: undefined values, or none at all when that pass only fills a
    /// depth copy — the single-sampled depth render of a multisampled three target with a depth texture, while the
    /// materials sample that target's resolved depth / colour); WebGPU rejects the whole submission (conflicting
    /// usages → a wgpu panic). Such a slot reads its fallback in that pass instead.</summary>
    // [pipeline] a fixed buffer (no array per pass when the attachments change: frames of many passes allocate nothing)
    private static GpuTexture?[] _attachedBuf = new GpuTexture?[16];
    private static int _attachedCount;
    private static ReadOnlySpan<GpuTexture?> _attached => _attachedBuf.AsSpan(0, _attachedCount);
    private static int _attachVersion;
    private int _lastAttachVersion = -1;
    internal static void SetPassAttachments(ReadOnlySpan<GpuTexture?> textures)
    {
        if (textures.SequenceEqual(_attached))
            return;
        if (textures.Length > _attachedBuf.Length)
            _attachedBuf = new GpuTexture?[textures.Length];
        textures.CopyTo(_attachedBuf);
        Array.Clear(_attachedBuf, textures.Length, _attachedBuf.Length - textures.Length);
        _attachedCount = textures.Length;
        _attachVersion++;
    }
    private static bool IsAttached(GpuTexture tex)
    {
        foreach (var a in _attached)
        if (ReferenceEquals(a, tex))
            return true;
        return false;
    }
    private void WarnFeedback(TextureBindingInfo t)
    {
        if (Environment.GetEnvironmentVariable("BDV_RHI_FEEDBACK") != "1")
            return;
        lock (_warnedSlots)
        if (_warnedSlots.Add("feedback:" + Name + "/" + t.Name))
            Console.WriteLine($"[webgpu] {Name}: {t.Name} samples a texture the pass renders into: it reads its fallback there");
    }

    /// <summary>[phase B] Can <paramref name="v"/> be bound to texture slot <paramref name="t"/>? A depth texture in a filterable
    /// slot, or a view of another dimension, would fail validation: the slot then reads its fallback (reported once).</summary>
    private bool Compatible(GpuTextureView v, TextureBindingInfo t)
    {
        var f = v.Texture.Format;
        bool depth = FormatInfo.IsDepth(f);
        bool ok = t.SampleKind switch
        {
            TextureSampleKind.Float => !depth && f is not (GpuFormat.R32Uint or GpuFormat.R32Sint or GpuFormat.Rgba32Uint)
                                       && (_d.Caps.Float32Filterable || f is not (GpuFormat.R32Float or GpuFormat.RG32Float or GpuFormat.Rgba32Float)),
            TextureSampleKind.UnfilterableFloat => f is not (GpuFormat.R32Uint or GpuFormat.R32Sint or GpuFormat.Rgba32Uint or GpuFormat.Depth24PlusStencil8 or GpuFormat.Depth24Plus),
            TextureSampleKind.Depth => depth,
            TextureSampleKind.Sint => f == GpuFormat.R32Sint,
            TextureSampleKind.Uint => f is GpuFormat.R32Uint or GpuFormat.Rgba32Uint,
            _ => true,
        };
        var dim = v.Texture.Dimension;
        bool dimOk = t.Dim switch
        {
            TextureDim.Cube => dim == TextureDimension.Cube && v.Equals(v.Texture.View),
            TextureDim.D2Array => dim == TextureDimension.D2Array,
            TextureDim.D3 => dim == TextureDimension.D3,
            TextureDim.CubeArray => dim == TextureDimension.CubeArray && v.Equals(v.Texture.View),   // [shadows]
            _ => dim == TextureDimension.D2 || !ReferenceEquals(v, v.Texture.View),
        };
        if (ok && dimOk)
            return true;
        // [wyrdmark-perf-render] warned once per program and slot without building the key string again (it was built on every
        // check: a slot that keeps reading its fallback — the cut-out shadow programs' — allocated per draw)
        if (_warnedNames.Add(t.Name))
            lock (_warnedSlots)
            if (_warnedSlots.Add(Name + "/" + t.Name))
                Console.WriteLine($"[webgpu] {Name}: {t.Name} ({t.GlslType}, {t.SampleKind}) cannot read a {f} {dim} texture: it reads its fallback");
        return false;
    }
    private readonly HashSet<string> _warnedNames = new();   // [wyrdmark-perf-render] this program's slots already warned (main thread)
    private static readonly HashSet<string> _warnedSlots = new();

    public void Dispose()
    {
        _disposed = true;   // [malleus-memdiet]
        foreach (var p in _pipelines.Values)
            p.Dispose();
        if (_creating != null)   // [malleus-perf] pipelines still being created: dispose them when they arrive
        {
            foreach (var (t, _) in _creating.Values)
            {
                Interlocked.Decrement(ref _pendingPipelines);
                t.ContinueWith(x => { if (x.IsCompletedSuccessfully) x.Result.Dispose(); });
            }
            _creating.Clear();
        }
        foreach (var g in _texGroups.Values)
            g.Dispose();
        foreach (var g in _ringGroups.Values)
            g.Dispose();
        foreach (var g in _storageGroups.Values)
            g.Dispose();
        _defaults?.Dispose();
        PipelineLayout.Dispose();
        FrameLayout.Dispose();
        MaterialLayout.Dispose();
        ObjectLayout.Dispose();
        StorageLayout?.Dispose();
        Vertex.Dispose();
        Fragment.Dispose();
    }
}

/// <summary>[wave 3 perf] Render pipelines created by translated programs (process-wide) and the time it took — on Metal
/// each one is an MSL translation (naga) + a library compile: most of a WebGPU launch's extra startup.</summary>
public static class PipelineStats
{
    public static int Created;
    /// <summary>Milliseconds the main thread spent creating pipelines (synchronous creations).</summary>
    public static double Milliseconds;
    /// <summary>[malleus-perf] Pipelines created on worker threads (RhiGl.AsyncPipelines) and their summed creation time.</summary>
    public static int CreatedAsync;
    public static double AsyncMilliseconds;
    private static readonly object Lock = new();
    internal static void Add(double ms, bool background = false)
    {
        lock (Lock)
        {
            Created++;
            if (background)
            {
                CreatedAsync++;
                AsyncMilliseconds += ms;
            }
            else
                Milliseconds += ms;
        }
    }
}

/// <summary>[wave 3 perf] The vertex / index buffers bound in one render pass: a set that changes nothing is skipped (RhiGl
/// re-sets a mesh's buffers for every draw; wgpu replays each set into Metal at CommandEncoder.Finish). Reset per pass.</summary>
public sealed class VertexSlotCache
{
    private readonly GpuBuffer?[] _b = new GpuBuffer?[16];
    private readonly ulong[] _o = new ulong[16], _s = new ulong[16];
    private GpuBuffer? _ib;
    private ulong _ibOff;
    private IndexFormat _ibFmt;
    public void Reset()
    {
        Array.Clear(_b);
        _ib = null;
    }
    public void SetVertex(GpuRenderCommands pass, int slot, GpuBuffer b, ulong offset, ulong size = ulong.MaxValue)
    {
        if ((uint)slot < (uint)_b.Length)
        {
            if (ReferenceEquals(_b[slot], b) && _o[slot] == offset && _s[slot] == size)
                return;
            _b[slot] = b;
            _o[slot] = offset;
            _s[slot] = size;
        }
        pass.SetVertexBuffer(slot, b, offset, size);
    }
    public void SetIndex(GpuRenderCommands pass, GpuBuffer b, IndexFormat fmt, ulong offset)
    {
        if (ReferenceEquals(_ib, b) && _ibOff == offset && _ibFmt == fmt)
            return;
        _ib = b;
        _ibOff = offset;
        _ibFmt = fmt;
        pass.SetIndexBuffer(b, fmt, offset);
    }
}

/// <summary>GL's texture units on the RHI: <c>Activate(unit)</c> becomes <see cref="Set"/>; programs resolve their
/// samplers' units against this table when they bind.</summary>
public sealed class GpuTextureUnits
{
    private readonly (GpuTextureView? view, GpuSampler? sampler)[] _units = new (GpuTextureView?, GpuSampler?)[32];
    /// <summary>Bumped whenever a unit's binding actually changes (programs reuse their last texture group until then).</summary>
    public int Version
    {
        get; private set;
    }
    public void Set(int unit, GpuTextureView view, GpuSampler sampler)
    {
        if (ReferenceEquals(_units[unit].view, view) && ReferenceEquals(_units[unit].sampler, sampler))
            return;
        _units[unit] = (view, sampler);
        _buffers[unit] = default;
        Version++;
    }
    public (GpuTextureView? view, GpuSampler? sampler) Get(int unit) => (uint)unit < _units.Length ? _units[unit] : (null, null);
    public void Clear()
    {
        Array.Clear(_units);
        Array.Clear(_buffers);
        Version++;
    }
    /// <summary>[phase B] Unbind a unit (GL glBindTexture(target, 0)).</summary>
    public void Unset(int unit)
    {
        if ((uint)unit >= _units.Length)
            return;
        if (_units[unit].view == null && _units[unit].sampler == null && _buffers[unit].buffer == null)
            return;
        _units[unit] = (null, null);
        _buffers[unit] = default;
        Version++;
    }

    private readonly (GpuBuffer? buffer, ulong offset, ulong size)[] _buffers = new (GpuBuffer?, ulong, ulong)[32];
    /// <summary>[phase B] A buffer texture on a unit (glTexBuffer): read by programs whose <c>samplerBuffer</c> uniform names
    /// that unit (WebGPU: a read-only storage buffer).</summary>
    public void SetBuffer(int unit, GpuBuffer? buffer, ulong offset, ulong size)
    {
        if ((uint)unit >= _buffers.Length)
            return;
        var b = _buffers[unit];
        if (ReferenceEquals(b.buffer, buffer) && b.offset == offset && b.size == size && _units[unit].view == null)
            return;
        _buffers[unit] = (buffer, offset, size);
        _units[unit] = (null, null);
        Version++;
    }
    public (GpuBuffer? buffer, ulong offset, ulong size) GetBuffer(int unit) => (uint)unit < _buffers.Length ? _buffers[unit] : default;

    private static readonly Dictionary<(GpuDevice, TextureDim, TextureSampleKind), GpuTexture> Fallbacks = new();   // [wyrdmark-perf-render] (was keyed by a formatted string: one per lookup)
    private static readonly Dictionary<(GpuDevice, string), GpuSampler> Samplers = new();

    /// <summary>A 1×1 stand-in for an unbound sampler (white; depth 1 for depth/unfilterable lookups).</summary>
    internal static GpuTextureView Fallback(GpuDevice d, TextureBindingInfo t)
    {
        lock (Fallbacks)
        {
            if (Fallbacks.TryGetValue((d, t.Dim, t.SampleKind), out var tex))
                return tex.View;
            string key = $"{t.Dim}/{t.SampleKind}";
            bool depth = t.SampleKind == TextureSampleKind.Depth;
            var fmt = depth ? GpuFormat.Depth32Float : t.SampleKind switch
            {
                TextureSampleKind.UnfilterableFloat => GpuFormat.R32Float,
                TextureSampleKind.Sint => GpuFormat.R32Sint,
                TextureSampleKind.Uint => GpuFormat.R32Uint,
                _ => GpuFormat.Rgba8Unorm,
            };
            var dim = t.Dim switch
            {
                TextureDim.Cube => TextureDimension.Cube,
                TextureDim.D2Array => TextureDimension.D2Array,
                TextureDim.D3 => TextureDimension.D3,
                TextureDim.CubeArray => TextureDimension.CubeArray /* [shadows] */,
                _ => TextureDimension.D2
            };
            tex = d.CreateTexture(new TextureDesc
            {
                Width = 1,
                Height = 1,
                DepthOrLayers = dim is TextureDimension.Cube or TextureDimension.CubeArray ? 6 : 1,
                MipLevels = 1,
                Format = fmt,
                Dimension = dim,
                SampleCount = 1,
                Usage = TextureUsage.Sampled | (depth ? TextureUsage.RenderTarget : TextureUsage.CopyDst),
                Label = "fallback." + key
            });
            if (!depth)
            {
                byte[] px = fmt == GpuFormat.R32Float ? BitConverter.GetBytes(1f) : fmt is GpuFormat.R32Sint or GpuFormat.R32Uint ? new byte[4] : new byte[] { 255, 255, 255, 255 };
                for (int l = 0; l < tex.DepthOrLayers; l++)
                    d.WriteTexture(tex, px, 4, 0, 0, 1, 1, 0, l);
            }
            else
            {
                var enc = d.CreateCommandEncoder();
                enc.BeginRenderPass(new RenderPassDesc { Depth = new DepthAttachment(tex.View, LoadAction.Clear, 1f) }).End();
                d.Submit(enc.Finish());
            }
            Fallbacks[(d, t.Dim, t.SampleKind)] = tex;
            return tex.View;
        }
    }

    /// <summary>[integration] The shared engine samplers (<see cref="GlslTranslateOptions.SharedEngineSamplers"/>): clamp +
    /// trilinear (<paramref name="filtering"/>) or clamp + nearest, one of each per device.</summary>
    internal static GpuSampler SharedSampler(GpuDevice d, bool filtering)
    {
        string key = filtering ? "shared-lin" : "shared-near";
        lock (Samplers)
        {
            if (Samplers.TryGetValue((d, key), out var s))
                return s;
            s = d.CreateSampler(filtering ? SamplerDesc.Linear(AddressMode.ClampToEdge, mips: true) : SamplerDesc.Nearest(AddressMode.ClampToEdge));
            Samplers[(d, key)] = s;
            return s;
        }
    }

    internal static GpuSampler FallbackSampler(GpuDevice d, TextureBindingInfo t)
    {
        string key = t.Comparison ? "cmp" : t.SampleKind == TextureSampleKind.Float ? "lin" : "near";
        lock (Samplers)
        {
            if (Samplers.TryGetValue((d, key), out var s))
                return s;
            var desc = key == "lin" ? SamplerDesc.Linear(AddressMode.Repeat, mips: false) : SamplerDesc.Nearest(AddressMode.ClampToEdge);
            if (t.Comparison)
                desc.Compare = CompareFunction.LessEqual;
            s = d.CreateSampler(desc);
            Samplers[(d, key)] = s;
            return s;
        }
    }
}

/// <summary>[phase B] GL keeps sampling state on the texture; WebGPU slots fix the sampler kind. A filtering sampler bound to a
/// non-filtering slot (an unfilterable-float texture), or a plain sampler bound to a comparison slot, gets a twin with the
/// same addressing (nearest / with a LessEqual compare).</summary>
internal static class SamplerTwins
{
    private static readonly Dictionary<(GpuDevice, GpuSampler, int), GpuSampler> Twins = new();

    public static GpuSampler Adapt(GpuDevice d, GpuSampler s, TextureBindingInfo t)
    {
        var desc = s.Desc;
        bool filtering = desc.MinFilter == FilterMode.Linear || desc.MagFilter == FilterMode.Linear || desc.MipFilter == FilterMode.Linear;
        int kind;
        if (t.Comparison)
        {
            if (desc.Compare != null)
                return s;
            kind = 1;
        }
        else if (desc.Compare != null)
            kind = 2;
        else if (t.SampleKind != TextureSampleKind.Float && filtering)
            kind = 3;
        else
            return s;
        lock (Twins)
        {
            if (Twins.TryGetValue((d, s, kind), out var tw) && !tw.IsDisposed)
                return tw;
            var nd = desc;
            if (kind == 1)
                nd.Compare = CompareFunction.LessEqual;
            if (kind == 2)
                nd.Compare = null;
            if (kind == 3 || (kind == 2 && t.SampleKind != TextureSampleKind.Float))
            {
                nd.MinFilter = nd.MagFilter = nd.MipFilter = FilterMode.Nearest;
                nd.MaxAnisotropy = 1;
            }
            if (nd.MaxAnisotropy > 1 && !(nd.MinFilter == FilterMode.Linear && nd.MagFilter == FilterMode.Linear && nd.MipFilter == FilterMode.Linear))
                nd.MaxAnisotropy = 1;
            tw = d.CreateSampler(nd);
            if (Twins.Count > 512)
                Twins.Clear();
            Twins[(d, s, kind)] = tw;
            return tw;
        }
    }
}

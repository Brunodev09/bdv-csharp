using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using BdvEngine.Rhi.Shaders;

namespace BdvEngine;

/// <summary>The kind of one <see cref="ComputeKernel"/> binding.</summary>
public enum ComputeBinding
{
    Uniform, ReadBuffer, WriteBuffer
}

/// <summary>
/// [malleus-vfx] A GLSL compute kernel that reads and writes the engine's vertex / instance buffers on the GPU (WebGPU) —
/// GPU-driven particles, crowds, debris: the kernel evaluates per-instance state into a <see cref="MeshAttributeBuffer"/>
/// that an instanced <see cref="Mesh"/> draws from, in the same frame, with no CPU readback.
/// <code>
/// var src = new MeshAttributeBuffer(cpuFloats, 36);                         // CPU-written (dirty ranges uploaded)
/// var dst = new MeshAttributeBuffer(capacity * 20, 20, gpuWritten: true);   // GPU-written, never uploaded
/// mesh.SetAttribute(new MeshAttribute("r0", dst, 4, 0, divisor: 1)); …       // the draw reads the kernel's output
/// var k = new ComputeKernel("sim", glsl, (0, ComputeBinding.Uniform), (1, ComputeBinding.ReadBuffer), (2, ComputeBinding.WriteBuffer));
/// k.Bind(1, src); k.Bind(2, dst);
/// k.SetUniforms(in myStd140Struct); k.Dispatch(count);                      // per frame, before the frame renders
/// </code>
/// The GLSL is a <c>#version 450</c> compute body after the engine's two lines (<c>#version 450</c>,
/// <c>layout(local_size_x = GroupSize) in;</c>); it declares its bindings itself, in set 0:
/// <c>layout(std140, set = 0, binding = 0) uniform P { … };</c>, <c>layout(std430, set = 0, binding = 1) readonly buffer S
/// { vec4 src[]; };</c>, <c>layout(std430, set = 0, binding = 2) buffer D { vec4 dst[]; };</c>. Uniform blocks: std140 —
/// keep the C# struct to vec4 / mat4 members (<see cref="StructLayoutAttribute"/> Sequential) so the layouts agree.
/// Storage buffers are <c>readonly</c> or read-write: WebGPU has no write-only storage buffers (no <c>writeonly</c> qualifier).
/// <para><see cref="Supported"/> is false on OpenGL 4.1 (no compute): keep a vertex-shader path there. The dispatch is recorded
/// into the frame's command stream before the frame's render passes (call it from the game update), so the draws of the
/// same frame read its output; the RHI orders the buffers' CPU uploads before it and submits first when an earlier draw
/// of the open encoder still reads a buffer it rewrites.</para>
/// </summary>
public sealed class ComputeKernel : IDisposable
{
    /// <summary>Compute shaders exist on this device (WebGPU).</summary>
    public static bool Supported => Gfx.Rhi is { } r && r.Device.Caps.Compute;

    public readonly string Name;
    public readonly int GroupSize;
    private readonly (int Binding, ComputeBinding Kind)[] _layout;
    private readonly MeshAttributeBuffer?[] _bufs;
    private readonly GpuBuffer?[] _bound;
    private GpuBuffer? _uniforms;
    private GpuComputePipeline? _pipe;
    private GpuBindGroupLayout? _bgl;
    private GpuBindGroup? _group;
    private bool _failed;
    private readonly string _src, _label;
    /// <summary>Dispatches recorded (stats).</summary>
    public long Dispatches
    {
        get; private set;
    }

    public ComputeKernel(string name, string glsl, params (int Binding, ComputeBinding Kind)[] bindings) : this(name, glsl, 64, bindings) { }
    public ComputeKernel(string name, string glsl, int groupSize, params (int Binding, ComputeBinding Kind)[] bindings)
    {
        Name = name;
        GroupSize = groupSize;
        _layout = bindings;
        int max = 0;
        foreach (var b in bindings)
            max = Math.Max(max, b.Binding);
        _bufs = new MeshAttributeBuffer?[max + 1];
        _bound = new GpuBuffer?[max + 1];
        _src = "#version 450\nlayout(local_size_x = " + groupSize + ") in;\n" + glsl;
        _label = "compute." + name;   // (built once: Dispatch allocates nothing)
    }

    /// <summary>False once the kernel failed to build (logged once): the caller falls back to its vertex path.</summary>
    public bool Ok => !_failed && Supported;

    /// <summary>Bind a storage buffer: a CPU-written attribute buffer (its pending ranges are uploaded at each dispatch) or a
    /// GPU-written one (<see cref="MeshAttributeBuffer.GpuWritten"/>).</summary>
    public void Bind(int binding, MeshAttributeBuffer buffer) => _bufs[binding] = buffer;

    /// <summary>The uniform block (binding 0): an unmanaged std140-compatible struct, uploaded with the next dispatch.</summary>
    public void SetUniforms<T>(in T value) where T : unmanaged
    {
        var src = MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value));
        if (_ubytes.Length != src.Length)
            _ubytes = new byte[src.Length];   // once (allocation-free per frame)
        src.CopyTo(_ubytes);
        _pending = _ubytes;
    }
    /// <summary>The raw std140 bytes (the caller keeps the array).</summary>
    public void SetUniforms(byte[] std140) => _pending = std140;
    private ReadOnlyMemory<byte> _pending;
    private byte[] _ubytes = Array.Empty<byte>();

    /// <summary>Record one dispatch of ⌈<paramref name="invocations"/> / GroupSize⌉ groups in its own compute pass. False when
    /// compute is unavailable or the kernel failed (then <see cref="Ok"/> is false).</summary>
    public bool Dispatch(int invocations)
    {
        if (!Ok || invocations <= 0)
            return Ok;
        _one[0] = this;
        _oneN[0] = invocations;
        DispatchBatch(_one, _oneN);
        _one[0] = null!;
        return Ok;
    }
    [ThreadStatic] private static ComputeKernel[]? _oneArr;
    [ThreadStatic] private static int[]? _oneNArr;
    private static ComputeKernel[] _one => _oneArr ??= new ComputeKernel[1];
    private static int[] _oneN => _oneNArr ??= new int[1];

    /// <summary>Record several kernels' dispatches in ONE compute pass (in order; later kernels see earlier ones' writes —
    /// WebGPU orders dispatches within a pass). Each kernel's buffers and uniforms are made ready first. A kernel that fails
    /// is skipped and its <see cref="Ok"/> turns false (check it after). Allocation-free.</summary>
    public static void DispatchBatch(ReadOnlySpan<ComputeKernel> kernels, ReadOnlySpan<int> invocations)
    {
        if (!Supported)
            return;
        var rhi = Gfx.Rhi!;
        int ready = 0;
        for (int i = 0; i < kernels.Length; i++)
        {
            var k = kernels[i];
            k._ready = k.Ok && invocations[i] > 0 && k.Prepare(rhi);
            if (k._ready)
                ready++;
        }
        if (ready == 0)
            return;
        GpuComputePass? cp = null;
        for (int i = 0; i < kernels.Length; i++)
        {
            var k = kernels[i];
            if (!k._ready)
                continue;
            cp ??= rhi.BeginComputePass(k._label);
            cp.SetPipeline(k._pipe!);
            cp.SetBindGroup(0, k._group!);
            cp.Dispatch((invocations[i] + k.GroupSize - 1) / k.GroupSize);
            k.Dispatches++;
        }
        cp?.End();
    }
    private bool _ready;

    /// <summary>Build on first use, make the bound buffers current on the GPU, upload the uniforms, (re)build the bind group.</summary>
    private bool Prepare(RhiGl rhi)
    {
        try
        {
            Build(rhi);
            var gl = Gfx.Ctx;
            bool regroup = _group == null;
            foreach (var (b, kind) in _layout)
            {
                if (kind == ComputeBinding.Uniform)
                    continue;
                var mb = _bufs[b] ?? throw new InvalidOperationException($"ComputeKernel '{Name}': binding {b} has no buffer");
                uint name = mb.Ensure(gl);
                var gpu = rhi.GpuBufferOf(name) ?? throw new InvalidOperationException($"ComputeKernel '{Name}': binding {b} has no GPU storage");
                rhi.MarkBufferUsed(name);
                if (!ReferenceEquals(gpu, _bound[b]))
                {
                    _bound[b] = gpu;
                    regroup = true;
                }
            }
            if (!_pending.IsEmpty)
            {
                int n = (_pending.Length + 15) & ~15;
                if (_uniforms == null || (int)_uniforms.Size < n)
                {
                    if (_uniforms != null)
                        rhi.Bury(_uniforms);
                    _uniforms = rhi.Device.CreateBuffer(new BufferDesc((ulong)Math.Max(n, 16), BufferUsage.Uniform | BufferUsage.CopyDst, _label));
                    regroup = true;
                }
                rhi.Upload(_uniforms, 0, _pending.Span);
            }
            if (regroup)
            {
                if (_group != null)
                    rhi.Bury(_group);
                var entries = new BindGroupEntry[_layout.Length];
                for (int i = 0; i < _layout.Length; i++)
                {
                    var (b, kind) = _layout[i];
                    entries[i] = BindGroupEntry.Buf(b, kind == ComputeBinding.Uniform ? _uniforms ?? throw new InvalidOperationException($"ComputeKernel '{Name}': no uniforms set") : _bound[b]!);
                }
                _group = rhi.Device.CreateBindGroup(new BindGroupDesc { Layout = _bgl!, Entries = entries, Label = _label });
            }
            return true;
        }
        catch (Exception e)
        {
            _failed = true;
            Console.Error.WriteLine($"[compute] kernel '{Name}' unavailable ({e.Message.Split('\n')[0]}): the caller's vertex path takes over");
            if (Environment.GetEnvironmentVariable("BDV_COMPUTE_VERBOSE") == "1")
                Console.Error.WriteLine(e.Message);
            return false;
        }
    }

    private void Build(RhiGl rhi)
    {
        if (_pipe != null)
            return;
        var d = rhi.Device;
        var spv = ShadercCompiler.CompileToSpirv(_src, GlslStage.Compute, out var log, optimize: true)
                  ?? throw new InvalidOperationException("compile: " + log);
        var entries = new BindGroupLayoutEntry[_layout.Length];
        for (int i = 0; i < _layout.Length; i++)
        {
            var (b, kind) = _layout[i];
            entries[i] = kind == ComputeBinding.Uniform ? BindGroupLayoutEntry.Uniform(b, ShaderStage.Compute)
                       : BindGroupLayoutEntry.Storage(b, ShaderStage.Compute, readOnly: kind == ComputeBinding.ReadBuffer);
        }
        _bgl = d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = entries, Label = "compute." + Name });
        var m = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Spirv = spv, EntryPoint = "main", Label = "compute." + Name });
        _pipe = d.CreateComputePipeline(new ComputePipelineDesc { Layout = d.CreatePipelineLayout(_bgl), Module = m, Label = "compute." + Name });
    }

    public void Dispose()
    {
        _group?.Dispose();
        _uniforms?.Dispose();
        _pipe?.Dispose();
        _bgl?.Dispose();
        _group = null;
        _uniforms = null;
        _pipe = null;
        _bgl = null;
    }
}

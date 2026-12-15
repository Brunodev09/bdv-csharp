#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
#:property AllowUnsafeBlocks=true
// Draw-heavy benchmark: N unique objects (own transform + colour, one of M meshes) through every submission path.
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend gl     --mode gl-uniform --objects 20000
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend gl     --mode plain      --objects 20000
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode plain      --objects 20000
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode plain-ssbo --objects 20000
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode gpu        --objects 20000   (compute cull + DrawIndexedIndirect per mesh)
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode gpu-multi  --objects 20000   (compute cull + one MultiDrawIndexedIndirect over N args)
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode mt --threads 4 --objects 20000  (plain, encoded as render bundles on worker threads)
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode mt-passes --threads 4 --objects 20000  (plain, one command encoder + pass per worker thread)
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode static-bundles               (everything pre-recorded once)
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode mt-ssbo --threads 4           (one encoder + pass per worker, storage-buffer
//                                                                                                          object data + firstInstance: no per-draw rebinding)
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode plain-imm  --objects 20000   (object data as 80 bytes of immediates
//                                                                                                         = push constants per draw; wgpu-native feature)
//   dotnet run -c Release sketches/webgpu_bench.cs -- --backend webgpu --mode plain-split --objects 20000  (plain, but the per-frame block in
//                                                                                                         group 0 set once and the object block alone in group 1)
//   ... --mode mt-passes --groups-per-thread : each worker rebinds its OWN bind group objects (no shared refcount between threads)
// Flags: --meshes M (64), --frames F measured (240) after --warmup W (60), --headless (default here), --shot png, --check (gate:
// verify the GPU cull's visible count against the CPU cull).
// Output: one "BENCH ..." line with medians: frame (wall, frame start to frame start), cpu (main-thread CPU per frame),
// encode (CPU cull + record), submit, and visible / draw counts.
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine;
using BdvEngine.Rhi;
using BdvEngine.Rhi.Gl;
using Silk.NET.OpenGL;

var o = RhiHostOptions.FromArgs(args);
if (!args.Contains("--window")) o.Headless = true;
o.VSync = false;
o.Width = 1280; o.Height = 720;
var app = new Bench(args);
o.ExitAfter = app.Warmup + app.Frames;
if (o.ShotPath != null) o.ShotFrame = app.Warmup + app.Frames;
RhiHost.Run(o, app);

[StructLayout(LayoutKind.Sequential)] struct FrameU { public Matrix4x4 ViewProj; public Vector4 Light; }
[StructLayout(LayoutKind.Sequential)] struct ObjU { public Matrix4x4 Model; public Vector4 Color; }
[StructLayout(LayoutKind.Sequential)] struct ObjS { public Matrix4x4 Model; public Vector4 Color; public Vector4 Sphere; public uint Mesh, P0, P1, P2; }   // 112 B
[StructLayout(LayoutKind.Sequential)] unsafe struct CullU { public fixed float Planes[24]; public uint Count, P0, P1, P2; }
[StructLayout(LayoutKind.Sequential)] struct DrawArgs { public uint IndexCount, InstanceCount, FirstIndex; public int BaseVertex; public uint FirstInstance; }

sealed unsafe class Bench : IRhiApp
{
    public readonly int Objects, Meshes, Frames, Warmup, Threads;
    readonly string _mode;
    readonly bool _check, _groupsPerThread, _ringPerThread;
    // scene
    ObjS[] _objs = null!;
    (int firstIndex, int indexCount, int baseVertex, float radius)[] _mesh = null!;
    int[] _order = null!;           // objects sorted by mesh
    float[] _verts = null!; uint[] _indices = null!;
    // gpu
    GpuDevice _d = null!;
    GpuBuffer _vb = null!, _ib = null!, _frameBuf = null!, _objBuf = null!, _visBuf = null!, _argsBuf = null!, _argsTemplate = null!, _cullBuf = null!;
    GpuRenderPipeline _pipe = null!;
    GpuBindGroup[] _groups = null!;
    GpuBindGroup[][] _threadGroups = Array.Empty<GpuBindGroup[]>();   // [thread][frame slot] with --groups-per-thread
    GpuBindGroupLayout _bglObj = null!;                                 // plain-split: group 1 = the object block alone
    GpuBindGroup _frameGroup = null!;
    GpuBindGroup[] _objGroups = Array.Empty<GpuBindGroup>();
    UniformRing[] _threadRings = Array.Empty<UniformRing>();          // --ring-per-thread: each worker appends to its own ring
    GpuBindGroup[][] _threadRingGroups = Array.Empty<GpuBindGroup[]>();
    GpuBindGroup _ssboGroup = null!, _cullGroup = null!;
    GpuComputePipeline _cull = null!;
    UniformRing _ring = null!;
    int _ringVersion;
    GpuBindGroupLayout _bgl = null!;
    GpuRenderBundle[]? _staticBundles;
    // raw GL path
    uint _glProg, _glVao; int _locVP, _locModel, _locColor, _locLight;
    // stats
    readonly List<double> _frame = new(), _cpu = new(), _enc = new(), _sub = new(), _worker = new(), _rec = new(), _fin = new();
    readonly Stopwatch _sw = Stopwatch.StartNew();
    double _lastWall, _lastCpu;
    int _visible, _draws;
    Matrix4x4 _vp;
    Vector4[] _planes = new Vector4[6];

    public Bench(string[] args)
    {
        string? Val(string f) { int i = Array.IndexOf(args, f); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        Objects = int.TryParse(Val("--objects"), out var n) ? n : 20000;
        Meshes = int.TryParse(Val("--meshes"), out var m) ? m : 64;
        Frames = int.TryParse(Val("--frames-measured") ?? Val("--measure"), out var f) ? f : 240;
        Warmup = int.TryParse(Val("--warmup"), out var w) ? w : 60;
        Threads = int.TryParse(Val("--threads"), out var t) ? t : 4;
        _mode = Val("--mode") ?? "plain";
        _check = args.Contains("--check");
        _groupsPerThread = args.Contains("--groups-per-thread");
        _ringPerThread = args.Contains("--ring-per-thread");
    }

    // ── shaders ──
    const string Lambert = "let l = max(dot(normalize(v.n), fr.light.xyz), 0.0) * 0.75 + 0.25; return vec4<f32>(v.col.rgb * l, 1.0);";
    const string WgslCommon = BdvEngine.Rhi.WebGpu.WgpuDevice.WgslClip + @"
struct Frame { viewProj: mat4x4<f32>, light: vec4<f32> };
struct VO { @builtin(position) pos: vec4<f32>, @location(0) n: vec3<f32>, @location(1) col: vec4<f32> };
@group(0) @binding(0) var<uniform> fr: Frame;
";
    const string WgslPlain = WgslCommon + @"
struct Obj { model: mat4x4<f32>, color: vec4<f32> };
@group(0) @binding(1) var<uniform> obj: Obj;
@vertex fn vs(@location(0) p: vec3<f32>, @location(1) n: vec3<f32>) -> VO {
    var o: VO; let w = obj.model * vec4<f32>(p, 1.0); o.pos = bdv_clip(fr.viewProj * w);
    o.n = (obj.model * vec4<f32>(n, 0.0)).xyz; o.col = obj.color; return o;
}
@fragment fn fs(v: VO) -> @location(0) vec4<f32> { " + Lambert + " }";
    const string WgslSplit = WgslCommon + @"
struct Obj { model: mat4x4<f32>, color: vec4<f32> };
@group(1) @binding(0) var<uniform> obj: Obj;
@vertex fn vs(@location(0) p: vec3<f32>, @location(1) n: vec3<f32>) -> VO {
    var o: VO; let w = obj.model * vec4<f32>(p, 1.0); o.pos = bdv_clip(fr.viewProj * w);
    o.n = (obj.model * vec4<f32>(n, 0.0)).xyz; o.col = obj.color; return o;
}
@fragment fn fs(v: VO) -> @location(0) vec4<f32> { " + Lambert + " }";
    const string WgslImm = WgslCommon + @"
struct Obj { model: mat4x4<f32>, color: vec4<f32> };
var<immediate> obj: Obj;
@vertex fn vs(@location(0) p: vec3<f32>, @location(1) n: vec3<f32>) -> VO {
    var o: VO; let w = obj.model * vec4<f32>(p, 1.0); o.pos = bdv_clip(fr.viewProj * w);
    o.n = (obj.model * vec4<f32>(n, 0.0)).xyz; o.col = obj.color; return o;
}
@fragment fn fs(v: VO) -> @location(0) vec4<f32> { " + Lambert + " }";
    const string WgslObjs = @"
struct Obj { model: mat4x4<f32>, color: vec4<f32>, sphere: vec4<f32>, mesh: vec4<u32> };
@group(0) @binding(1) var<storage, read> objs: array<Obj>;
";
    // instance_index includes firstInstance: plain-ssbo / gpu-multi / static bundles pass the object index there;
    // gpu (per-mesh indirect) passes the mesh's base in the compacted visible list.
    static string WgslSsbo(bool indirect) => WgslCommon + WgslObjs + (indirect ? "@group(0) @binding(2) var<storage, read> vis: array<u32>;\n" : "") + @"
@vertex fn vs(@location(0) p: vec3<f32>, @location(1) n: vec3<f32>, @builtin(instance_index) ii: u32) -> VO {
    let ob = objs[" + (indirect ? "vis[ii]" : "ii") + @"];
    var o: VO; let w = ob.model * vec4<f32>(p, 1.0); o.pos = bdv_clip(fr.viewProj * w);
    o.n = (ob.model * vec4<f32>(n, 0.0)).xyz; o.col = ob.color; return o;
}
@fragment fn fs(v: VO) -> @location(0) vec4<f32> { " + Lambert + " }";
    const string WgslCull = WgslObjs + @"
struct Cull { planes: array<vec4<f32>, 6>, count: u32, perObject: u32, p1: u32, p2: u32 };
@group(0) @binding(0) var<uniform> cu: Cull;
@group(0) @binding(2) var<storage, read_write> args: array<atomic<u32>>;
@group(0) @binding(3) var<storage, read_write> vis: array<u32>;
@compute @workgroup_size(64) fn cull(@builtin(global_invocation_id) id: vec3<u32>) {
    let i = id.x;
    if (i >= cu.count) { return; }
    let s = objs[i].sphere;
    var inside = 1u;
    for (var p = 0u; p < 6u; p = p + 1u) {
        if (dot(cu.planes[p].xyz, s.xyz) + cu.planes[p].w < -s.w) { inside = 0u; }
    }
    if (cu.perObject != 0u) { atomicStore(&args[i * 5u + 1u], inside); return; }   // one indirect record per object
    if (inside == 0u) { return; }
    let m = objs[i].mesh.x;
    let slot = atomicAdd(&args[m * 5u + 1u], 1u);
    let base = atomicLoad(&args[m * 5u + 4u]);
    vis[base + slot] = i;
}";
    const string GlslPlainV = @"#version 410 core
layout(location = 0) in vec3 p; layout(location = 1) in vec3 n;
layout(std140) uniform Frame { mat4 viewProj; vec4 light; };
layout(std140) uniform Obj { mat4 model; vec4 color; };
out vec3 v_n; out vec4 v_col;
void main() { vec4 w = model * vec4(p, 1.0); gl_Position = viewProj * w; v_n = (model * vec4(n, 0.0)).xyz; v_col = color; }";
    const string GlslPlainF = @"#version 410 core
layout(std140) uniform Frame { mat4 viewProj; vec4 light; };
in vec3 v_n; in vec4 v_col; out vec4 o;
void main() { float l = max(dot(normalize(v_n), light.xyz), 0.0) * 0.75 + 0.25; o = vec4(v_col.rgb * l, 1.0); }";
    const string GlslRawV = @"#version 410 core
layout(location = 0) in vec3 p; layout(location = 1) in vec3 n;
uniform mat4 u_viewProj, u_model; uniform vec4 u_color;
out vec3 v_n; out vec4 v_col;
void main() { vec4 w = u_model * vec4(p, 1.0); gl_Position = u_viewProj * w; v_n = (u_model * vec4(n, 0.0)).xyz; v_col = u_color; }";
    const string GlslRawF = @"#version 410 core
uniform vec4 u_light; in vec3 v_n; in vec4 v_col; out vec4 o;
void main() { float l = max(dot(normalize(v_n), u_light.xyz), 0.0) * 0.75 + 0.25; o = vec4(v_col.rgb * l, 1.0); }";

    public void Init(RhiFrame f)
    {
        _d = f.Device;
        bool gl = _d.Backend == GraphicsBackend.Gl;
        if (!gl && _mode == "gl-uniform") throw new ArgumentException("gl-uniform needs --backend gl");
        if (gl && _mode is "gpu" or "gpu-multi" or "plain-ssbo" or "static-bundles" or "mt-ssbo" or "plain-imm") throw new ArgumentException($"{_mode} needs compute/storage buffers (WebGPU)");
        BuildScene();
        _vb = _d.CreateBuffer(new BufferDesc((ulong)_verts.Length * 4, BufferUsage.Vertex | BufferUsage.CopyDst, "bench.vb"));
        _d.WriteBuffer<float>(_vb, 0, _verts);
        _ib = _d.CreateBuffer(new BufferDesc((ulong)_indices.Length * 4, BufferUsage.Index | BufferUsage.CopyDst, "bench.ib"));
        _d.WriteBuffer<uint>(_ib, 0, _indices);
        _frameBuf = _d.CreateBuffer(new BufferDesc(256, BufferUsage.Uniform | BufferUsage.CopyDst, "bench.frame"));
        var vbl = new[] { new VertexBufferLayout { Stride = 24, Attributes = new[] { new VertexAttribute(0, VertexFormat.Float32x3, 0), new VertexAttribute(1, VertexFormat.Float32x3, 12) } } };

        if (_mode == "gl-uniform") { InitRawGl(); return; }

        bool ssbo = _mode is "plain-ssbo" or "gpu" or "gpu-multi" or "static-bundles" or "mt-ssbo";
        bool indirectVis = _mode == "gpu";
        GpuShaderModule vs, fs;
        if (gl)
        {
            vs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Glsl = GlslPlainV, Label = "bench.vs" });
            fs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Glsl = GlslPlainF, Label = "bench.fs" });
        }
        else if (_mode == "plain-imm")
        {
            vs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Wgsl = WgslImm, EntryPoint = "vs", Label = "bench.vs" });
            fs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Wgsl = WgslImm, EntryPoint = "fs", Label = "bench.fs" });
        }
        else if (_mode == "plain-split")
        {
            vs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Wgsl = WgslSplit, EntryPoint = "vs", Label = "bench.vs" });
            fs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Wgsl = WgslSplit, EntryPoint = "fs", Label = "bench.fs" });
        }
        else
        {
            string src = ssbo ? WgslSsbo(indirectVis) : WgslPlain;
            vs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Vertex, Wgsl = src, EntryPoint = "vs", Label = "bench.vs" });
            fs = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Fragment, Wgsl = src, EntryPoint = "fs", Label = "bench.fs" });
        }
        var entries = new List<BindGroupLayoutEntry> { BindGroupLayoutEntry.Uniform(0, ShaderStage.VertexFragment, glName: "Frame") };
        if (ssbo)
        {
            entries.Add(BindGroupLayoutEntry.Storage(1, ShaderStage.Vertex));
            if (indirectVis) entries.Add(BindGroupLayoutEntry.Storage(2, ShaderStage.Vertex));
        }
        else if (_mode is not ("plain-imm" or "plain-split")) entries.Add(BindGroupLayoutEntry.Uniform(1, ShaderStage.Vertex, dynamic: true, minSize: 80, glName: "Obj"));
        _bgl = _d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = entries.ToArray() });
        if (_mode == "plain-split") _bglObj = _d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = new[] { BindGroupLayoutEntry.Uniform(0, ShaderStage.Vertex, dynamic: true, minSize: 80, glName: "Obj") } });
        _pipe = _d.CreateRenderPipeline(new RenderPipelineDesc
        {
            Layout = _mode == "plain-imm" ? ((BdvEngine.Rhi.WebGpu.WgpuDevice)_d).CreatePipelineLayout(80, _bgl) : _mode == "plain-split" ? _d.CreatePipelineLayout(_bgl, _bglObj) : _d.CreatePipelineLayout(_bgl),
            Vertex = vs, Fragment = fs, VertexBuffers = vbl,
            ColorTargets = new[] { new ColorTargetState(f.ColorFormat) },
            DepthStencil = new DepthStencilState(f.DepthFormat, true, CompareFunction.Less), Label = "bench",
        });

        if (_mode == "plain-imm")
        {
            _ssboGroup = _d.CreateBindGroup(new BindGroupDesc { Layout = _bgl, Entries = new[] { BindGroupEntry.Buf(0, _frameBuf, 0, 80) } });
            return;
        }
        if (_mode == "plain-split")
        {
            _ring = new UniformRing(_d, Math.Max(1 << 20, Objects * 256 + 4096));
            _frameGroup = _d.CreateBindGroup(new BindGroupDesc { Layout = _bgl, Entries = new[] { BindGroupEntry.Buf(0, _frameBuf, 0, 80) } });
            _objGroups = _ring.Buffers.Select(b => _d.CreateBindGroup(new BindGroupDesc { Layout = _bglObj, Entries = new[] { BindGroupEntry.Buf(0, b, 0, 80) } })).ToArray();
            _ringVersion = _ring.Version;
            return;
        }
        if (!ssbo)
        {
            _ring = new UniformRing(_d, Math.Max(1 << 20, Objects * 256 + 4096));
            MakeRingGroups();
            if (_ringPerThread)
            {
                _threadRings = Enumerable.Range(0, Threads).Select(_ => new UniformRing(_d, Math.Max(1 << 20, Objects * 256 / Threads + 4096))).ToArray();
                _threadRingGroups = _threadRings.Select(r => r.Buffers.Select(b => _d.CreateBindGroup(new BindGroupDesc { Layout = _bgl, Entries = new[] { BindGroupEntry.Buf(0, _frameBuf, 0, 80), BindGroupEntry.Buf(1, b, 0, 80) } })).ToArray()).ToArray();
            }
            return;
        }
        _objBuf = _d.CreateBuffer(new BufferDesc((ulong)(Objects * sizeof(ObjS)), BufferUsage.Storage | BufferUsage.CopyDst, "bench.objs"));
        _d.WriteBuffer<ObjS>(_objBuf, 0, _objs);
        _visBuf = _d.CreateBuffer(new BufferDesc((ulong)Objects * 4, BufferUsage.Storage | BufferUsage.CopyDst | BufferUsage.CopySrc, "bench.visible"));
        var rg = new List<BindGroupEntry> { BindGroupEntry.Buf(0, _frameBuf, 0, 80), BindGroupEntry.Buf(1, _objBuf) };
        if (indirectVis) rg.Add(BindGroupEntry.Buf(2, _visBuf));
        _ssboGroup = _d.CreateBindGroup(new BindGroupDesc { Layout = _bgl, Entries = rg.ToArray() });

        if (_mode is "gpu" or "gpu-multi")
        {
            bool perObject = _mode == "gpu-multi";
            int records = perObject ? Objects : Meshes;
            var args = new DrawArgs[records];
            if (perObject)
                for (int i = 0; i < Objects; i++) { var me = _mesh[_objs[i].Mesh]; args[i] = new DrawArgs { IndexCount = (uint)me.indexCount, FirstIndex = (uint)me.firstIndex, BaseVertex = me.baseVertex, FirstInstance = (uint)i }; }
            else
            {
                var counts = new int[Meshes];
                foreach (var ob in _objs) counts[ob.Mesh]++;
                uint b = 0;
                for (int m = 0; m < Meshes; m++) { args[m] = new DrawArgs { IndexCount = (uint)_mesh[m].indexCount, FirstIndex = (uint)_mesh[m].firstIndex, BaseVertex = _mesh[m].baseVertex, FirstInstance = b }; b += (uint)counts[m]; }
            }
            _argsTemplate = _d.CreateBuffer(new BufferDesc((ulong)(records * 20), BufferUsage.CopySrc | BufferUsage.CopyDst, "bench.args0"));
            _d.WriteBuffer<DrawArgs>(_argsTemplate, 0, args);
            _argsBuf = _d.CreateBuffer(new BufferDesc((ulong)(records * 20), BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDst | BufferUsage.CopySrc, "bench.args"));
            _cullBuf = _d.CreateBuffer(new BufferDesc((ulong)sizeof(CullU), BufferUsage.Uniform | BufferUsage.CopyDst, "bench.cull"));
            var cm = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = WgslCull, EntryPoint = "cull", Label = "bench.cull" });
            var cbgl = _d.CreateBindGroupLayout(new BindGroupLayoutDesc
            {
                Entries = new[]
                {
                    BindGroupLayoutEntry.Uniform(0, ShaderStage.Compute), BindGroupLayoutEntry.Storage(1, ShaderStage.Compute),
                    BindGroupLayoutEntry.Storage(2, ShaderStage.Compute, readOnly: false), BindGroupLayoutEntry.Storage(3, ShaderStage.Compute, readOnly: false),
                },
            });
            _cull = _d.CreateComputePipeline(new ComputePipelineDesc { Layout = _d.CreatePipelineLayout(cbgl), Module = cm, Label = "bench.cull" });
            _cullGroup = _d.CreateBindGroup(new BindGroupDesc
            {
                Layout = cbgl,
                Entries = new[] { BindGroupEntry.Buf(0, _cullBuf), BindGroupEntry.Buf(1, _objBuf), BindGroupEntry.Buf(2, _argsBuf), BindGroupEntry.Buf(3, _visBuf) },
            });
        }
        if (_mode == "static-bundles")
        {
            // Pre-record every object once (no culling: a static scene's command stream never changes).
            int per = (Objects + Threads - 1) / Threads;
            _staticBundles = new GpuRenderBundle[Threads];
            Parallel.For(0, Threads, t =>
            {
                var be = _d.CreateRenderBundleEncoder(new RenderBundleEncoderDesc { ColorFormats = new[] { f.ColorFormat }, DepthFormat = f.DepthFormat });
                be.SetPipeline(_pipe); be.SetBindGroup(0, _ssboGroup); be.SetVertexBuffer(0, _vb); be.SetIndexBuffer(_ib, IndexFormat.Uint32);
                for (int k = t * per; k < Math.Min(Objects, (t + 1) * per); k++)
                {
                    int i = _order[k]; var me = _mesh[_objs[i].Mesh];
                    be.DrawIndexed(me.indexCount, 1, me.firstIndex, me.baseVertex, i);
                }
                _staticBundles[t] = be.Finish();
            });
        }
    }

    void MakeRingGroups()
    {
        _groups = _ring.Buffers.Select(b => _d.CreateBindGroup(new BindGroupDesc { Layout = _bgl, Entries = new[] { BindGroupEntry.Buf(0, _frameBuf, 0, 80), BindGroupEntry.Buf(1, b, 0, 80) } })).ToArray();
        if (_groupsPerThread)
            _threadGroups = Enumerable.Range(0, Threads).Select(_ => _ring.Buffers.Select(b => _d.CreateBindGroup(new BindGroupDesc { Layout = _bgl, Entries = new[] { BindGroupEntry.Buf(0, _frameBuf, 0, 80), BindGroupEntry.Buf(1, b, 0, 80) } })).ToArray()).ToArray();
        _ringVersion = _ring.Version;
    }

    void InitRawGl()
    {
        var gl = ((GlDevice)_d).Api;
        uint Compile(ShaderType t, string src)
        {
            uint s = gl.CreateShader(t); gl.ShaderSource(s, src); gl.CompileShader(s);
            gl.GetShader(s, ShaderParameterName.CompileStatus, out int ok);
            if (ok == 0) throw new Exception(gl.GetShaderInfoLog(s));
            return s;
        }
        _glProg = gl.CreateProgram();
        gl.AttachShader(_glProg, Compile(ShaderType.VertexShader, GlslRawV));
        gl.AttachShader(_glProg, Compile(ShaderType.FragmentShader, GlslRawF));
        gl.LinkProgram(_glProg);
        _locVP = gl.GetUniformLocation(_glProg, "u_viewProj"); _locModel = gl.GetUniformLocation(_glProg, "u_model");
        _locColor = gl.GetUniformLocation(_glProg, "u_color"); _locLight = gl.GetUniformLocation(_glProg, "u_light");
        _glVao = gl.GenVertexArray();
        gl.BindVertexArray(_glVao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, ((GlBuffer)_vb).GlId);
        gl.EnableVertexAttribArray(0); gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 24, (void*)0);
        gl.EnableVertexAttribArray(1); gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, 24, (void*)12);
        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, ((GlBuffer)_ib).GlId);
        gl.BindVertexArray(0);
        ((GlDevice)_d).ResetStateCache();
    }

    // ── scene ──

    void BuildScene()
    {
        var rng = new Random(1234);
        var verts = new List<float>(); var idx = new List<uint>();
        _mesh = new (int, int, int, float)[Meshes];
        for (int m = 0; m < Meshes; m++)
        {
            int baseVertex = verts.Count / 6, firstIndex = idx.Count;
            int k = m / 3;
            switch (m % 3)
            {
                case 0: Sphere(verts, idx, baseVertex, 6 + k % 6 * 2, 4 + k % 5); break;
                case 1: Box(verts, idx, baseVertex, 1 + k % 3); break;
                default: Cylinder(verts, idx, baseVertex, 6 + k % 8 * 2); break;
            }
            // indices were appended relative to 0 (baseVertex applies at draw time)
            _mesh[m] = (firstIndex, idx.Count - firstIndex, baseVertex, 1.75f);
        }
        _verts = verts.ToArray(); _indices = idx.ToArray();
        float S = MathF.Sqrt(Objects) * 1.6f;
        _objs = new ObjS[Objects];
        for (int i = 0; i < Objects; i++)
        {
            int mesh = rng.Next(Meshes);
            float sc = 0.4f + (float)rng.NextDouble() * 0.8f;
            var pos = new Vector3(((float)rng.NextDouble() * 2 - 1) * S, (float)rng.NextDouble() * 6f, ((float)rng.NextDouble() * 2 - 1) * S);
            var rot = Quaternion.CreateFromYawPitchRoll((float)rng.NextDouble() * 6.28f, (float)rng.NextDouble() * 6.28f, 0);
            var model = Matrix4x4.CreateScale(sc) * Matrix4x4.CreateFromQuaternion(rot) * Matrix4x4.CreateTranslation(pos);
            var col = new Vector4(0.3f + (float)rng.NextDouble() * 0.7f, 0.3f + (float)rng.NextDouble() * 0.7f, 0.3f + (float)rng.NextDouble() * 0.7f, 1);
            _objs[i] = new ObjS { Model = model, Color = col, Sphere = new Vector4(pos, sc * _mesh[mesh].radius), Mesh = (uint)mesh };
        }
        _order = Enumerable.Range(0, Objects).OrderBy(i => _objs[i].Mesh).ToArray();
        Console.WriteLine($"[bench] {Objects} objects, {Meshes} meshes, {_indices.Length / 3} triangles in the pool, avg {_objs.Average(o => _mesh[o.Mesh].indexCount) / 3:F0} tris/object");
    }

    static void Add(List<float> v, Vector3 p, Vector3 n) { v.Add(p.X); v.Add(p.Y); v.Add(p.Z); v.Add(n.X); v.Add(n.Y); v.Add(n.Z); }

    static void Sphere(List<float> v, List<uint> idx, int bv, int seg, int rings)
    {
        int start = v.Count / 6;
        for (int r = 0; r <= rings; r++)
            for (int s = 0; s <= seg; s++)
            {
                float th = MathF.PI * r / rings, ph = 2 * MathF.PI * s / seg;
                var n = new Vector3(MathF.Sin(th) * MathF.Cos(ph), MathF.Cos(th), MathF.Sin(th) * MathF.Sin(ph));
                Add(v, n, n);
            }
        for (int r = 0; r < rings; r++)
            for (int s = 0; s < seg; s++)
            {
                uint a = (uint)(start - bv + r * (seg + 1) + s), b = a + (uint)(seg + 1);
                idx.Add(a); idx.Add(a + 1); idx.Add(b); idx.Add(a + 1); idx.Add(b + 1); idx.Add(b);
            }
    }

    static void Box(List<float> v, List<uint> idx, int bv, int n)
    {
        Vector3[] normals = { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ };
        foreach (var nn in normals)
        {
            var u = MathF.Abs(nn.Y) > 0.5f ? Vector3.UnitX : Vector3.UnitY;
            var t = Vector3.Cross(nn, u); u = Vector3.Cross(t, nn);
            int start = v.Count / 6;
            for (int y = 0; y <= n; y++)
                for (int x = 0; x <= n; x++)
                    Add(v, nn + (x / (float)n * 2 - 1) * t + (y / (float)n * 2 - 1) * u, nn);
            for (int y = 0; y < n; y++)
                for (int x = 0; x < n; x++)
                {
                    uint a = (uint)(start - bv + y * (n + 1) + x), b = a + (uint)(n + 1);
                    idx.Add(a); idx.Add(b); idx.Add(a + 1); idx.Add(a + 1); idx.Add(b); idx.Add(b + 1);
                }
        }
    }

    static void Cylinder(List<float> v, List<uint> idx, int bv, int seg)
    {
        int start = v.Count / 6;
        for (int s = 0; s <= seg; s++)
        {
            float ph = 2 * MathF.PI * s / seg;
            var n = new Vector3(MathF.Cos(ph), 0, MathF.Sin(ph));
            Add(v, n + new Vector3(0, -1, 0), n); Add(v, n + new Vector3(0, 1, 0), n);
        }
        for (int s = 0; s < seg; s++)
        {
            uint a = (uint)(start - bv + s * 2);
            idx.Add(a); idx.Add(a + 1); idx.Add(a + 2); idx.Add(a + 2); idx.Add(a + 1); idx.Add(a + 3);
        }
    }

    // ── per frame ──

    void Camera(RhiFrame f)
    {
        float S = MathF.Sqrt(Objects) * 1.6f;
        float a = f.Index * 0.004f;
        var eye = new Vector3(MathF.Cos(a) * S * 0.55f, 14f, MathF.Sin(a) * S * 0.55f);
        var view = Matrix4x4.CreateLookAt(eye, new Vector3(0, 2, 0), Vector3.UnitY);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(1.05f, f.Width / (float)f.Height, 0.5f, S * 3f);
        _vp = view * proj;   // GL-style clip (z in [-w, w])
        var m = _vp;
        Vector4 c0 = new(m.M11, m.M21, m.M31, m.M41), c1 = new(m.M12, m.M22, m.M32, m.M42), c2 = new(m.M13, m.M23, m.M33, m.M43), c3 = new(m.M14, m.M24, m.M34, m.M44);
        _planes[0] = c3 + c0; _planes[1] = c3 - c0; _planes[2] = c3 + c1; _planes[3] = c3 - c1; _planes[4] = c3 + c2; _planes[5] = c3 - c2;
        for (int i = 0; i < 6; i++) _planes[i] /= new Vector3(_planes[i].X, _planes[i].Y, _planes[i].Z).Length();
        var fu = new FrameU { ViewProj = _vp, Light = new Vector4(Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f)), 0) };
        _d.WriteBuffer(_frameBuf, 0, fu);
    }

    bool Visible(in ObjS o)
    {
        var s = o.Sphere;
        for (int p = 0; p < 6; p++)
        {
            var pl = _planes[p];
            if (pl.X * s.X + pl.Y * s.Y + pl.Z * s.Z + pl.W < -s.W) return false;
        }
        return true;
    }

    public void Frame(RhiFrame f)
    {
        double wall0 = _sw.Elapsed.TotalMilliseconds, cpu0 = ThreadCpu.Seconds() * 1000;
        if (f.Index > Warmup) { _frame.Add(wall0 - _lastWall); _cpu.Add(cpu0 - _lastCpu); }
        _lastWall = wall0; _lastCpu = cpu0;

        Camera(f);
        double workerMs = 0;
        var enc = _d.CreateCommandEncoder("bench");
        var clear = new Vector4(0.55f, 0.62f, 0.72f, 1);
        var passDesc = new RenderPassDesc { Color = new[] { new ColorAttachment(f.Color.View, LoadAction.Clear, clear) }, Depth = new DepthAttachment(f.Depth.View) };
        _visible = 0; _draws = 0;

        switch (_mode)
        {
            case "gl-uniform":
            {
                // the engine's current model: CPU cull, glUniform* + glDraw* per object
                var pass = enc.BeginRenderPass(passDesc); pass.End();
                _d.Submit(enc.Finish());
                var gl = ((GlDevice)_d).Api;
                gl.UseProgram(_glProg);
                gl.BindVertexArray(_glVao);
                gl.Enable(EnableCap.DepthTest); gl.DepthFunc(DepthFunction.Less); gl.DepthMask(true);
                gl.Enable(EnableCap.CullFace); gl.CullFace(TriangleFace.Back); gl.Disable(EnableCap.Blend);
                var vp = _vp;
                gl.UniformMatrix4(_locVP, 1, false, (float*)&vp);
                var light = Vector3.Normalize(new Vector3(0.4f, 1f, 0.3f));
                gl.Uniform4(_locLight, light.X, light.Y, light.Z, 0);
                foreach (int i in _order)
                {
                    ref var ob = ref _objs[i];
                    if (!Visible(ob)) continue;
                    var me = _mesh[ob.Mesh];
                    fixed (Matrix4x4* mp = &ob.Model) gl.UniformMatrix4(_locModel, 1, false, (float*)mp);
                    gl.Uniform4(_locColor, ob.Color.X, ob.Color.Y, ob.Color.Z, ob.Color.W);
                    gl.DrawElementsBaseVertex(PrimitiveType.Triangles, (uint)me.indexCount, DrawElementsType.UnsignedInt, (void*)(me.firstIndex * 4), me.baseVertex);
                    _visible++; _draws++;
                }
                gl.BindVertexArray(0);
                ((GlDevice)_d).ResetStateCache();
                double t1 = _sw.Elapsed.TotalMilliseconds;
                Record(f, wall0, t1, t1, 0);
                return;
            }
            case "plain":
            {
                if (_ring.Version != _ringVersion) MakeRingGroups();
                var g = _groups[_ring.FrameSlot];
                var pass = enc.BeginRenderPass(passDesc);
                pass.SetPipeline(_pipe); pass.SetVertexBuffer(0, _vb); pass.SetIndexBuffer(_ib, IndexFormat.Uint32);
                foreach (int i in _order)
                {
                    ref var ob = ref _objs[i];
                    if (!Visible(ob)) continue;
                    var me = _mesh[ob.Mesh];
                    uint off = _ring.Push(new ObjU { Model = ob.Model, Color = ob.Color });
                    pass.SetBindGroup(0, g, off);
                    pass.DrawIndexed(me.indexCount, 1, me.firstIndex, me.baseVertex);
                    _visible++; _draws++;
                }
                pass.End();
                break;
            }
            case "mt":
            {
                if (_ring.Version != _ringVersion) MakeRingGroups();
                var g = _groups[_ring.FrameSlot];
                var bundles = new GpuRenderBundle[Threads];
                var vis = new int[Threads]; var cpu = new double[Threads];
                int per = (Objects + Threads - 1) / Threads;
                RunWorkers(t =>
                {
                    double c0 = ThreadCpu.Seconds();
                    var be = _d.CreateRenderBundleEncoder(new RenderBundleEncoderDesc { ColorFormats = new[] { f.ColorFormat }, DepthFormat = f.DepthFormat });
                    be.SetPipeline(_pipe); be.SetVertexBuffer(0, _vb); be.SetIndexBuffer(_ib, IndexFormat.Uint32);
                    int n = 0;
                    for (int k = t * per; k < Math.Min(Objects, (t + 1) * per); k++)
                    {
                        int i = _order[k];
                        ref var ob = ref _objs[i];
                        if (!Visible(ob)) continue;
                        var me = _mesh[ob.Mesh];
                        uint off = _ring.Push(new ObjU { Model = ob.Model, Color = ob.Color });
                        be.SetBindGroup(0, g, off);
                        be.DrawIndexed(me.indexCount, 1, me.firstIndex, me.baseVertex);
                        n++;
                    }
                    bundles[t] = be.Finish();
                    vis[t] = n;
                    cpu[t] = (ThreadCpu.Seconds() - c0) * 1000;
                });
                _visible = _draws = vis.Sum();
                workerMs = cpu.Sum();
                var pass = enc.BeginRenderPass(passDesc);
                pass.ExecuteBundles(bundles);
                pass.End();
                foreach (var b in bundles) b.Dispose();
                break;
            }
            case "mt-passes":
            {
                // Parallel encoding the wgpu way: each worker records its own command encoder + render pass (Load), so
                // wgpu's validation AND its Metal encoding (done at pass End) run on the workers; the main thread only
                // clears and submits the command buffers in order.
                if (_ring.Version != _ringVersion) MakeRingGroups();
                var g = _groups[_ring.FrameSlot];
                var clearPass = enc.BeginRenderPass(passDesc); clearPass.End();
                var cmds = new GpuCommandBuffer[Threads + 1];
                var vis = new int[Threads]; var cpu = new double[Threads];
                int per = (Objects + Threads - 1) / Threads;
                var loadDesc = new RenderPassDesc { Color = new[] { new ColorAttachment(f.Color.View, LoadAction.Load) }, Depth = new DepthAttachment(f.Depth.View, LoadAction.Load) };
                var rec = new double[Threads]; var fin = new double[Threads];
                RunWorkers(t =>
                {
                    double c0 = ThreadCpu.Seconds(), w0 = _sw.Elapsed.TotalMilliseconds;
                    var ring = _ringPerThread ? _threadRings[t] : _ring;
                    var tg = _ringPerThread ? _threadRingGroups[t][ring.FrameSlot] : _groupsPerThread ? _threadGroups[t][_ring.FrameSlot] : g;
                    var we = _d.CreateCommandEncoder("worker");
                    var wp = we.BeginRenderPass(loadDesc);
                    wp.SetPipeline(_pipe); wp.SetVertexBuffer(0, _vb); wp.SetIndexBuffer(_ib, IndexFormat.Uint32);
                    int n = 0;
                    for (int k = t * per; k < Math.Min(Objects, (t + 1) * per); k++)
                    {
                        int i = _order[k];
                        ref var ob = ref _objs[i];
                        if (!Visible(ob)) continue;
                        var me = _mesh[ob.Mesh];
                        uint off = ring.Push(new ObjU { Model = ob.Model, Color = ob.Color });
                        wp.SetBindGroup(0, tg, off);
                        wp.DrawIndexed(me.indexCount, 1, me.firstIndex, me.baseVertex);
                        n++;
                    }
                    wp.End();
                    double w1 = _sw.Elapsed.TotalMilliseconds;
                    cmds[t + 1] = we.Finish();
                    rec[t] = w1 - w0; fin[t] = _sw.Elapsed.TotalMilliseconds - w1;
                    vis[t] = n;
                    cpu[t] = (ThreadCpu.Seconds() - c0) * 1000;
                });
                _visible = _draws = vis.Sum();
                workerMs = cpu.Sum();
                if (f.Index > Warmup) { _rec.Add(rec.Max()); _fin.Add(fin.Max()); }
                double tEnc2 = _sw.Elapsed.TotalMilliseconds;
                _ring.Flush();
                foreach (var r in _threadRings) r.Flush();
                cmds[0] = enc.Finish();
                _d.Submit(cmds);
                double tSub2 = _sw.Elapsed.TotalMilliseconds;
                _ring.NextFrame();
                foreach (var r in _threadRings) r.NextFrame();
                Record(f, wall0, tEnc2, tSub2, workerMs);
                return;
            }
            case "mt-ssbo":
            {
                // per-worker encoder + pass like mt-passes, but object data in a storage buffer indexed by firstInstance:
                // one SetBindGroup per pass, nothing shared per draw between the workers
                var clearPass = enc.BeginRenderPass(passDesc); clearPass.End();
                var cmds = new GpuCommandBuffer[Threads + 1];
                var vis = new int[Threads]; var cpu = new double[Threads]; var rec = new double[Threads]; var fin = new double[Threads];
                int per = (Objects + Threads - 1) / Threads;
                var loadDesc = new RenderPassDesc { Color = new[] { new ColorAttachment(f.Color.View, LoadAction.Load) }, Depth = new DepthAttachment(f.Depth.View, LoadAction.Load) };
                RunWorkers(t =>
                {
                    double c0 = ThreadCpu.Seconds(), w0 = _sw.Elapsed.TotalMilliseconds;
                    var we = _d.CreateCommandEncoder("worker");
                    var wp = we.BeginRenderPass(loadDesc);
                    wp.SetPipeline(_pipe); wp.SetBindGroup(0, _ssboGroup); wp.SetVertexBuffer(0, _vb); wp.SetIndexBuffer(_ib, IndexFormat.Uint32);
                    int n = 0;
                    for (int k = t * per; k < Math.Min(Objects, (t + 1) * per); k++)
                    {
                        int i = _order[k];
                        ref var ob = ref _objs[i];
                        if (!Visible(ob)) continue;
                        var me = _mesh[ob.Mesh];
                        wp.DrawIndexed(me.indexCount, 1, me.firstIndex, me.baseVertex, i);
                        n++;
                    }
                    wp.End();
                    double w1 = _sw.Elapsed.TotalMilliseconds;
                    cmds[t + 1] = we.Finish();
                    rec[t] = w1 - w0; fin[t] = _sw.Elapsed.TotalMilliseconds - w1;
                    vis[t] = n;
                    cpu[t] = (ThreadCpu.Seconds() - c0) * 1000;
                });
                _visible = _draws = vis.Sum();
                workerMs = cpu.Sum();
                if (f.Index > Warmup) { _rec.Add(rec.Max()); _fin.Add(fin.Max()); }
                double tEnc3 = _sw.Elapsed.TotalMilliseconds;
                cmds[0] = enc.Finish();
                _d.Submit(cmds);
                double tSub3 = _sw.Elapsed.TotalMilliseconds;
                Record(f, wall0, tEnc3, tSub3, workerMs);
                return;
            }
            case "plain-split":
            {
                var g = _objGroups[_ring.FrameSlot];
                var pass = enc.BeginRenderPass(passDesc);
                pass.SetPipeline(_pipe); pass.SetBindGroup(0, _frameGroup); pass.SetVertexBuffer(0, _vb); pass.SetIndexBuffer(_ib, IndexFormat.Uint32);
                foreach (int i in _order)
                {
                    ref var ob = ref _objs[i];
                    if (!Visible(ob)) continue;
                    var me = _mesh[ob.Mesh];
                    uint off = _ring.Push(new ObjU { Model = ob.Model, Color = ob.Color });
                    pass.SetBindGroup(1, g, off);
                    pass.DrawIndexed(me.indexCount, 1, me.firstIndex, me.baseVertex);
                    _visible++; _draws++;
                }
                pass.End();
                break;
            }
            case "plain-imm":
            {
                var pass = (BdvEngine.Rhi.WebGpu.WgpuRenderPass)enc.BeginRenderPass(passDesc);
                pass.SetPipeline(_pipe); pass.SetBindGroup(0, _ssboGroup); pass.SetVertexBuffer(0, _vb); pass.SetIndexBuffer(_ib, IndexFormat.Uint32);
                foreach (int i in _order)
                {
                    ref var ob = ref _objs[i];
                    if (!Visible(ob)) continue;
                    var me = _mesh[ob.Mesh];
                    var u = new ObjU { Model = ob.Model, Color = ob.Color };
                    pass.SetImmediates(0, MemoryMarshal.AsBytes(new ReadOnlySpan<ObjU>(in u)));
                    pass.DrawIndexed(me.indexCount, 1, me.firstIndex, me.baseVertex);
                    _visible++; _draws++;
                }
                pass.End();
                break;
            }
            case "plain-ssbo":
            {
                var pass = enc.BeginRenderPass(passDesc);
                pass.SetPipeline(_pipe); pass.SetBindGroup(0, _ssboGroup); pass.SetVertexBuffer(0, _vb); pass.SetIndexBuffer(_ib, IndexFormat.Uint32);
                foreach (int i in _order)
                {
                    ref var ob = ref _objs[i];
                    if (!Visible(ob)) continue;
                    var me = _mesh[ob.Mesh];
                    pass.DrawIndexed(me.indexCount, 1, me.firstIndex, me.baseVertex, i);
                    _visible++; _draws++;
                }
                pass.End();
                break;
            }
            case "static-bundles":
            {
                var pass = enc.BeginRenderPass(passDesc);
                pass.ExecuteBundles(_staticBundles!);
                pass.End();
                _visible = _draws = Objects;
                break;
            }
            case "gpu":
            case "gpu-multi":
            {
                bool perObject = _mode == "gpu-multi";
                var cu = new CullU { Count = (uint)Objects, P0 = perObject ? 1u : 0u };
                for (int p = 0; p < 6; p++) { cu.Planes[p * 4] = _planes[p].X; cu.Planes[p * 4 + 1] = _planes[p].Y; cu.Planes[p * 4 + 2] = _planes[p].Z; cu.Planes[p * 4 + 3] = _planes[p].W; }
                _d.WriteBuffer(_cullBuf, 0, cu);
                enc.CopyBufferToBuffer(_argsTemplate, 0, _argsBuf, 0, _argsBuf.Size);
                var cp = enc.BeginComputePass("cull");
                cp.SetPipeline(_cull); cp.SetBindGroup(0, _cullGroup); cp.Dispatch((Objects + 63) / 64);
                cp.End();
                var pass = enc.BeginRenderPass(passDesc);
                pass.SetPipeline(_pipe); pass.SetBindGroup(0, _ssboGroup); pass.SetVertexBuffer(0, _vb); pass.SetIndexBuffer(_ib, IndexFormat.Uint32);
                if (perObject) { pass.MultiDrawIndexedIndirect(_argsBuf, 0, Objects); _draws = 1; }
                else if (_d.Caps.MultiDrawIndirect) { pass.MultiDrawIndexedIndirect(_argsBuf, 0, Meshes); _draws = 1; }
                else { for (int m = 0; m < Meshes; m++) pass.DrawIndexedIndirect(_argsBuf, (ulong)(m * 20)); _draws = Meshes; }
                pass.End();
                _visible = -1;   // decided on the GPU
                break;
            }
        }
        double tEnc = _sw.Elapsed.TotalMilliseconds;
        _ring?.Flush();
        _d.Submit(enc.Finish());
        double tSub = _sw.Elapsed.TotalMilliseconds;
        _ring?.NextFrame();
        Record(f, wall0, tEnc, tSub, workerMs);
        if (_check && f.Index == Warmup && _mode is "gpu" or "gpu-multi") CheckGpuCull();
    }

    void Record(RhiFrame f, double wall0, double tEnc, double tSub, double workerMs)
    {
        if (f.Index <= Warmup) return;
        _enc.Add(tEnc - wall0); _sub.Add(tSub - tEnc); _worker.Add(workerMs);
    }

    /// <summary>Gate check: the GPU's visible count must equal the CPU frustum test's.</summary>
    void CheckGpuCull()
    {
        int cpu = 0;
        foreach (var ob in _objs) if (Visible(ob)) cpu++;
        var raw = _d.ReadBuffer(_argsBuf, 0, _argsBuf.Size);
        var args = MemoryMarshal.Cast<byte, DrawArgs>(raw);
        long gpu = 0;
        foreach (var a in args) gpu += a.InstanceCount;
        // and the compacted list must hold exactly the visible objects of each mesh
        bool listOk = true;
        if (_mode == "gpu")
        {
            var vis = MemoryMarshal.Cast<byte, uint>(_d.ReadBuffer(_visBuf, 0, _visBuf.Size));
            for (int m = 0; m < Meshes && listOk; m++)
                for (uint k = 0; k < args[m].InstanceCount; k++)
                {
                    uint id = vis[(int)(args[m].FirstInstance + k)];
                    if (id >= Objects || _objs[id].Mesh != m || !Visible(_objs[id])) { listOk = false; break; }
                }
        }
        Console.WriteLine($"CULLCHECK cpu={cpu} gpu={gpu} list={(listOk ? "ok" : "bad")} {(cpu == gpu && listOk ? "PASS" : "FAIL")}");
    }

    // Dedicated worker threads: Parallel.For would run one slice on the calling (main) thread.
    Thread[] _workers = Array.Empty<Thread>();
    Action<int>? _job;
    Barrier? _start, _done;
    void RunWorkers(Action<int> job)
    {
        if (_workers.Length != Threads)
        {
            _start = new Barrier(Threads + 1); _done = new Barrier(Threads + 1);
            _workers = new Thread[Threads];
            for (int t = 0; t < Threads; t++)
            {
                int id = t;
                _workers[t] = new Thread(() => { while (true) { _start!.SignalAndWait(); _job!(id); _done!.SignalAndWait(); } }) { IsBackground = true, Name = $"encode-{t}" };
                _workers[t].Start();
            }
        }
        _job = job;
        _start!.SignalAndWait();
        _done!.SignalAndWait();
    }

    static double Median(List<double> l) { if (l.Count == 0) return 0; var a = l.OrderBy(x => x).ToArray(); return a[a.Length / 2]; }
    static double P90(List<double> l) { if (l.Count == 0) return 0; var a = l.OrderBy(x => x).ToArray(); return a[(int)(a.Length * 0.9)]; }

    public void Shutdown()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string F(double v) => v.ToString("F3", inv);
        Console.WriteLine($"BENCH backend={_d.Backend} mode={_mode} objects={Objects} meshes={Meshes} visible={_visible} draws={_draws} " +
                          $"frame_ms={F(Median(_frame))} frame_p90={F(P90(_frame))} cpu_ms={F(Median(_cpu))} encode_ms={F(Median(_enc))} " +
                          $"submit_ms={F(Median(_sub))} worker_cpu_ms={F(Median(_worker))} threads={(_mode.StartsWith("mt") ? Threads : 1)} errors={_d.ErrorCount}" +
                          (_rec.Count > 0 ? $" worker_record_ms={F(Median(_rec))} worker_finish_ms={F(Median(_fin))}{(_groupsPerThread ? " groups=per-thread" : "")}{(_ringPerThread ? " ring=per-thread" : "")}" : ""));
        if (_d.ErrorCount > 0) Console.WriteLine($"LASTERROR {_d.LastError}");
    }
}

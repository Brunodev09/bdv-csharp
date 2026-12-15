#:project ../src/BdvEngine/BdvEngine.csproj
#:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
// WebGPU backend probes used by tools/check_webgpu.cs.
//   dotnet run sketches/webgpu_test.cs -- --mode device                      adapter, features, a compute dispatch read back
//   dotnet run sketches/webgpu_test.cs -- --mode shaders --corpus DIR        translate every <name>__<hash>.vert/.frag pair in DIR
//                                                                           (BDV_DUMP_GLSL output) and build WebGPU pipelines from it
//   dotnet run sketches/webgpu_test.cs -- --mode shaders-gl --corpus DIR     the same programs' GL flavour on the RHI's GL backend
//   dotnet run sketches/webgpu_test.cs -- --mode translator [--corpus DIR]   built-in translator cases (buffer textures ...) built on
//                                                                           the device; with a corpus also the C# layout vs SPIR-V check
//   dotnet run sketches/webgpu_test.cs -- --mode storage --backend webgpu|gl  buffer textures (samplerBuffer) read back through
//                                                                           translated shaders: storage buffers / GL buffer textures
//   dotnet run sketches/webgpu_test.cs -- --mode naga                        naga probes: raw std140 shapes read back through SPIR-V
//                                                                           and through naga's GLSL front end, and which GLSL/SPIR-V
//                                                                           constructs naga accepts (the reasons for the translator's rewrites)
//   dotnet run sketches/webgpu_test.cs -- --mode cache --corpus DIR [--cache-dir D] [--warm-only] [--keep]
//                                                                           the on-disk translation cache: cold vs warm, hits == fresh
using System.Diagnostics;
using System.Numerics;
using BdvEngine;
using BdvEngine.Rhi;
using BdvEngine.Rhi.Shaders;
using BdvEngine.Rhi.WebGpu;

string? Val(string f) { int i = Array.IndexOf(args, f); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
string mode = Val("--mode") ?? "device";
string? corpus = Val("--corpus");

switch (mode)
{
    case "device":
    {
        var sw = Stopwatch.StartNew();
        using var d = WgpuDevice.CreateHeadless();
        Console.WriteLine($"DEVICE ok adapter=\"{d.Caps.Adapter}\" backend=\"{d.Caps.Backend}\" created_ms={sw.Elapsed.TotalMilliseconds:F0} " +
                          $"compute={d.Caps.Compute} indirectFirstInstance={d.Caps.IndirectFirstInstance} multiDrawIndirect={d.Caps.MultiDrawIndirect} " +
                          $"maxTexture={d.Caps.MaxTextureSize} uboAlign={d.Caps.MinUniformBufferOffsetAlignment}");
        Console.WriteLine($"FEATURES {string.Join(",", d.EnabledFeatures)} library={BdvEngine.Rhi.WebGpu.Native.WgpuLibrary.Path}");
        // compute: out[i] = i * i + k
        const string wgsl = @"
struct P { k: u32 };
@group(0) @binding(0) var<uniform> p: P;
@group(0) @binding(1) var<storage, read_write> o: array<u32>;
@compute @workgroup_size(64) fn main(@builtin(global_invocation_id) id: vec3<u32>) { if (id.x < 1024u) { o[id.x] = id.x * id.x + p.k; } }";
        var m = d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = wgsl, Label = "test.cs" });
        var bgl = d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = new[] { BindGroupLayoutEntry.Uniform(0, ShaderStage.Compute), BindGroupLayoutEntry.Storage(1, ShaderStage.Compute, readOnly: false) } });
        var pipe = d.CreateComputePipeline(new ComputePipelineDesc { Layout = d.CreatePipelineLayout(bgl), Module = m });
        var ub = d.CreateBuffer(new BufferDesc(16, BufferUsage.Uniform | BufferUsage.CopyDst));
        d.WriteBuffer(ub, 0, 7u);
        var sb = d.CreateBuffer(new BufferDesc(4096, BufferUsage.Storage | BufferUsage.CopySrc));
        var g = d.CreateBindGroup(new BindGroupDesc { Layout = bgl, Entries = new[] { BindGroupEntry.Buf(0, ub), BindGroupEntry.Buf(1, sb) } });
        var enc = d.CreateCommandEncoder();
        var cp = enc.BeginComputePass();
        cp.SetPipeline(pipe); cp.SetBindGroup(0, g); cp.Dispatch(16); cp.End();
        d.Submit(enc.Finish());
        var data = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(d.ReadBuffer(sb, 0, 4096));
        int bad = 0;
        for (uint i = 0; i < 1024; i++) if (data[(int)i] != i * i + 7) bad++;
        Console.WriteLine($"COMPUTE {(bad == 0 ? "ok" : "BAD")} mismatches={bad} errors={d.ErrorCount}");
        break;
    }
    case "layout":
    {
        // std140 layout torture test through the GLSL bridge: every pixel of a 32x1 float target reads back one uniform.
        var o = RhiHostOptions.FromArgs(args);
        o.Headless = true; o.Width = 32; o.Height = 1; o.ExitAfter = 1; o.ColorFormat = GpuFormat.Rgba32Float;
        RhiHost.Run(o, new LayoutTest());
        break;
    }
    case "storage":
    {
        var o = RhiHostOptions.FromArgs(args);
        o.Headless = true; o.Width = 8; o.Height = 1; o.ExitAfter = 1; o.ColorFormat = GpuFormat.Rgba32Float;
        RhiHost.Run(o, new StorageTest());
        break;
    }
    case "translator":
    {
        using var d = WgpuDevice.CreateHeadless();
        d.LogErrors = false;
        var cases = TranslatorSuite.RunCases(tp => Suite.Validate(d, tp.Name, tp));
        foreach (var c in cases) Console.WriteLine($"  CASE {(c.Error == null ? "ok  " : "FAIL")} {c.Name}{(c.Error == null ? "" : ": " + Suite.Short(c.Error))}");
        Console.WriteLine($"TRANSLATOR cases={cases.Count} passed={cases.Count(c => c.Error == null)} errors={d.ErrorCount}");
        if (corpus != null && Directory.Exists(corpus))
        {
            // the C# std140/std430 layouts of every corpus program against glslang's SPIR-V (offsets, strides, bindings, stages)
            var r = TranslatorSuite.Run(corpus, tp => Suite.Validate(d, tp.Name, tp));
            foreach (var p in r.Programs.Where(p => p.LayoutMismatches.Count > 0).Take(5)) Console.WriteLine($"  MISMATCH {p.Name}: {Suite.Short(string.Join("; ", p.LayoutMismatches.Take(3)))}");
            Console.WriteLine($"LAYOUTCHECK total={r.Total} spirv={r.SpirvOk} layout_ok={r.LayoutOk} all_pass={r.Passed}");
        }
        break;
    }
    case "naga":
    {
        // what the current naga accepts and lays out right, independent of the translator's workarounds (docs/WEBGPU.md §5)
        using var d = WgpuDevice.CreateHeadless();
        d.LogErrors = false;
        NagaProbe.Run(d);
        break;
    }
    case "shaders":
    case "shaders-gl":
    {
        if (corpus == null || !Directory.Exists(corpus)) { Console.WriteLine("SHADERS no corpus"); return; }
        if (mode == "shaders")
        {
            using var d = WgpuDevice.CreateHeadless();
            d.LogErrors = false;
            Suite.Run(d, corpus);
        }
        else
        {
            var o = new RhiHostOptions { Backend = GraphicsBackend.Gl, Headless = true, Width = 64, Height = 64, ExitAfter = 1 };
            RhiHost.Run(o, new GlSuite(corpus));
        }
        break;
    }
    case "cache":
    {
        if (corpus == null || !Directory.Exists(corpus)) { Console.WriteLine("SHADERCACHE no corpus FAIL"); return; }
        CacheSuite.Run(corpus, Val("--cache-dir"), args.Contains("--warm-only"), args.Contains("--keep"));
        break;
    }
}

static class Suite
{
public static void Run(GpuDevice d, string corpus)
{
    var failures = new List<string>();
    int ok = 0, total = 0;
    var mandatory = new Dictionary<string, bool>();
    var times = new List<double>();
    var issues = new Dictionary<string, int>();
    foreach (var vert in Directory.GetFiles(corpus, "*.vert").OrderBy(f => f))
    {
        string frag = Path.ChangeExtension(vert, ".frag");
        if (!File.Exists(frag)) continue;
        string name = Path.GetFileNameWithoutExtension(vert);
        total++;
        string? err = null;
        var sw = Stopwatch.StartNew();
        TranslatedProgram? tp = null;
        try
        {
            tp = GlslTranslator.Translate(name, File.ReadAllText(vert), File.ReadAllText(frag));
            times.Add(sw.Elapsed.TotalMilliseconds);
            foreach (var i in tp.Issues) issues[i.Code] = issues.GetValueOrDefault(i.Code) + 1;
            if (!tp.Ok) err = "translate: " + string.Join("; ", tp.Issues.Where(i => i.Severity == IssueSeverity.Error).Select(i => i.Code + " " + i.Message));
            else err = Validate(d, name, tp);
        }
        catch (Exception e) { err = e.GetType().Name + ": " + e.Message; }
        if (err == null) ok++;
        else failures.Add($"{name}: {Short(err)}");
        foreach (var key in new[] { "mesh_lit", "mesh_pbr", "mesh_unlit", "mesh_inst_lit", "mesh_skinned_pbr", "depth_only", "MeshStandardMaterial", "hook_", "glsl_" })
            if (name.StartsWith(key + "__") || (key is "MeshStandardMaterial" or "hook_" or "glsl_" && name.Contains(key)))
                mandatory[key] = mandatory.GetValueOrDefault(key, true) && err == null;
    }
    foreach (var f in failures.Take(25)) Console.WriteLine("  FAIL " + f);
    Console.WriteLine("ISSUES " + string.Join(" ", issues.OrderByDescending(k => k.Value).Select(k => $"{k.Key}={k.Value}")));
    Console.WriteLine("MANDATORY " + string.Join(" ", mandatory.Select(k => $"{k.Key}={(k.Value ? "ok" : "FAIL")}")));
    times.Sort();
    Console.WriteLine($"SHADERS backend={d.Backend} total={total} ok={ok} failed={total - ok} translate_ms_median={(times.Count > 0 ? times[times.Count / 2] : 0):F1} errors={d.ErrorCount}");
}

public static string Short(string s) { s = s.Replace('\n', ' ').Replace("  ", " "); return s.Length > 300 ? s[..300] + "…" : s; }

/// <summary>Build the program on the device (modules, layouts, a pipeline with every input fed by constants).</summary>
public static string? Validate(GpuDevice d, string name, TranslatedProgram tp)
{
    try
    {
        using var p = new GpuGlslProgramProbe(d, name, tp);
        return null;
    }
    catch (Exception e) { return e.Message; }
}
}

sealed class GpuGlslProgramProbe : IDisposable
{
    readonly GpuGlslProgram _p;
    public GpuGlslProgramProbe(GpuDevice d, string name, TranslatedProgram tp)
    {
        _p = GpuGlslProgram.FromTranslated(d, name, tp);
        var outs = Math.Max(1, tp.Layout.FragmentOutputs.Count);
        _p.Pipeline(new GpuGlslProgram.PipelineState
        {
            Buffers = Array.Empty<VertexBufferLayout>(), BuffersKey = "none",
            ColorFormats = Enumerable.Repeat(GpuFormat.Rgba16Float, outs).ToArray(), DepthFormat = GpuFormat.Depth24Plus,
            Cull = CullMode.Back, DepthWrite = true, DepthCompare = CompareFunction.LessEqual, Topology = PrimitiveTopology.TriangleList,
        });
    }
    public void Dispose() => _p.Dispose();
}

sealed class GlSuite : IRhiApp
{
    readonly string _corpus;
    public GlSuite(string corpus) { _corpus = corpus; }
    public void Init(RhiFrame f) => Suite.Run(f.Device, _corpus);
    public void Frame(RhiFrame f) { }
}

/// <summary>Sets uniforms of every awkward std140 shape through GpuGlslProgram and reads them back from the GPU.</summary>
sealed class LayoutTest : IRhiApp
{
    const string Vs = "#version 410 core\nvoid main(){ vec2 q = vec2(float((gl_VertexID<<1)&2), float(gl_VertexID&2)); gl_Position = vec4(q*2.0-1.0,0.0,1.0); }";
    const string Fs = @"#version 410 core
struct S { vec3 p; float r; vec2 q; float w[2]; };
struct L { float bias; float nbias; float radius; vec2 size; };
uniform float a; uniform vec3 b; uniform float c;
uniform float arr[3]; uniform int iarr[2]; uniform vec2 v2arr[2]; uniform vec3 v3arr[2];
uniform mat3 m3; uniform mat2 m2; uniform mat4 m4; uniform bool flag; uniform S s[2]; uniform int count; uniform L ls[2]; uniform float tail;
out vec4 o;
void main() {
    int k = int(gl_FragCoord.x);
    vec4 v = vec4(-1.0);
    if (k == 0) v = vec4(a, c, 0.0, 0.0);
    else if (k == 1) v = vec4(b, 0.0);
    else if (k == 2) v = vec4(arr[0], arr[1], arr[2], 0.0);
    else if (k == 3) v = vec4(float(iarr[0]), float(iarr[1]), 0.0, 0.0);
    else if (k == 4) v = vec4(v2arr[0], v2arr[1]);
    else if (k == 5) v = vec4(v3arr[1], 0.0);
    else if (k == 6) v = vec4(m3[0], 0.0);
    else if (k == 7) v = vec4(m3[2], 0.0);
    else if (k == 8) v = vec4(m2[0], m2[1]);
    else if (k == 9) v = m4[3];
    else if (k == 10) v = vec4(flag ? 1.0 : 0.0, 0.0, 0.0, 0.0);
    else if (k == 11) v = vec4(s[1].p, s[1].r);
    else if (k == 12) v = vec4(s[1].q, s[0].w[1], s[1].w[0]);
    else if (k == 13) { float t = 0.0; for (int i = 0; i < count; i++) t += arr[i]; v = vec4(t, 0.0, 0.0, 0.0); }
    else if (k == 14) v = vec4(ls[1].size, ls[1].radius, ls[0].nbias);
    else if (k == 15) v = vec4(ls[1].bias, tail, 0.0, 0.0);
    o = v;
}";
    public void Init(RhiFrame f) { }
    public void Frame(RhiFrame f)
    {
        var d = f.Device;
        var p = GpuGlslProgram.Create(d, "layout", Vs, Fs);
        p.SetUniform("a", 1.5f); p.SetUniform("b", new Vector3(2, 3, 4)); p.SetUniform("c", 5f);
        p.SetUniform("arr[0]", 6f); p.SetUniform("arr[1]", 7f); p.SetUniform("arr[2]", 8f);
        p.SetUniform("iarr[0]", 9); p.SetUniform("iarr[1]", 10);
        p.SetUniform("v2arr[0]", new Vector2(11, 12)); p.SetUniform("v2arr[1]", new Vector2(13, 14));
        p.SetUniform("v3arr[1]", new Vector3(15, 16, 17));
        p.SetUniform("m3", new Matrix4x4(18, 19, 20, 0, 21, 22, 23, 0, 24, 25, 26, 0, 0, 0, 0, 1));
        p.SetUniform("m4", new Matrix4x4(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 27, 28, 29, 30));
        p.SetUniform("flag", true);
        p.SetUniform("s[1].p", new Vector3(31, 32, 33)); p.SetUniform("s[1].r", 34f); p.SetUniform("s[1].q", new Vector2(35, 36));
        p.SetUniform("s[0].w[1]", 37f); p.SetUniform("s[1].w[0]", 38f);
        p.SetUniform("count", 3);
        // three's DirectionalLightShadow shape: 24 bytes of members, a 32-byte std140 array stride
        p.SetUniform("ls[0].nbias", 42f); p.SetUniform("ls[1].bias", 43f); p.SetUniform("ls[1].radius", 41f); p.SetUniform("ls[1].size", new Vector2(39, 40));
        p.SetUniform("tail", 44f);
        var expect = new (int px, Vector4 v, int n)[]
        {
            (0, new(1.5f, 5, 0, 0), 2), (1, new(2, 3, 4, 0), 3), (2, new(6, 7, 8, 0), 3), (3, new(9, 10, 0, 0), 2), (4, new(11, 12, 13, 14), 4),
            (5, new(15, 16, 17, 0), 3), (6, new(18, 19, 20, 0), 3), (7, new(24, 25, 26, 0), 3), (9, new(27, 28, 29, 30), 4), (10, new(1, 0, 0, 0), 1),
            (11, new(31, 32, 33, 34), 4), (12, new(35, 36, 37, 38), 4), (13, new(21, 0, 0, 0), 1),
            (14, new(39, 40, 41, 42), 4), (15, new(43, 44, 0, 0), 2),
        };
        var ring = new UniformRing(d, 1 << 16);
        var pipe = p.Pipeline(new GpuGlslProgram.PipelineState { Buffers = Array.Empty<VertexBufferLayout>(), BuffersKey = "-", ColorFormats = new[] { f.ColorFormat },
                                                                 DepthFormat = GpuFormat.Undefined, Cull = CullMode.None, Topology = PrimitiveTopology.TriangleList, DepthCompare = CompareFunction.Always });
        var enc = d.CreateCommandEncoder();
        var pass = enc.BeginRenderPass(new RenderPassDesc { Color = new[] { new ColorAttachment(f.Color.View, LoadAction.Clear, new Vector4(-9)) } });
        pass.SetPipeline(pipe); p.Bind(pass, pipe, ring, null, 0, 1); pass.Draw(3); pass.End();
        ring.Flush(); d.Submit(enc.Finish());
        var px = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector4>(d.ReadTexture(f.Color));
        int bad = 0;
        foreach (var (x, v, n) in expect)
        {
            var g = px[x];
            bool ok = true;
            for (int c = 0; c < n; c++) if (MathF.Abs(g[c] - v[c]) > 1e-4f) ok = false;
            if (!ok) { bad++; Console.WriteLine($"  LAYOUT mismatch px{x}: got {g} want {v}"); }
        }
        Console.WriteLine($"LAYOUT backend={d.Backend} checked={expect.Length} mismatches={bad} {(bad == 0 ? "PASS" : "FAIL")} errors={d.ErrorCount}");
        p.Dispose(); ring.Dispose();
    }
}

/// <summary>Buffer textures through the GLSL bridge: a samplerBuffer read in the vertex stage, through a function parameter
/// and with textureSize, plus an isamplerBuffer, all read back from an 8x1 float target. WebGPU: read-only storage
/// buffers (group 2); GL: the same GpuBuffers as RGBA32F / RGBA32I buffer textures.</summary>
sealed class StorageTest : IRhiApp
{
    const string Vs = @"#version 410 core
uniform samplerBuffer items;
flat out vec4 v_first;
void main() {
    vec2 q = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    v_first = texelFetch(items, 0);
    gl_Position = vec4(q * 2.0 - 1.0, 0.0, 1.0);
}";
    const string Fs = @"#version 410 core
uniform samplerBuffer items;
uniform isamplerBuffer ids;
flat in vec4 v_first;
out vec4 o;
vec4 item(samplerBuffer b, int i) { return texelFetch(b, i); }
void main() {
    int k = int(gl_FragCoord.x);
    if (k == 0) o = v_first;
    else if (k < 5) o = item(items, k);
    else if (k == 5) o = vec4(texelFetch(ids, 1));
    else if (k == 6) o = vec4(float(textureSize(items)), float(textureSize(ids)), 0.0, 0.0);
    else o = vec4(-1.0);
}";
    public void Init(RhiFrame f) { }
    public void Frame(RhiFrame f)
    {
        var d = f.Device;
        var p = GpuGlslProgram.Create(d, "storage", Vs, Fs);
        var itemData = new float[8 * 4];
        for (int i = 0; i < 8; i++) for (int c = 0; c < 4; c++) itemData[i * 4 + c] = 10 * i + c + 1;
        var ids = new int[] { 5, -6, 7, -8, 9, -10, 11, -12 };
        var items = d.CreateBuffer(new BufferDesc(sizeof(float) * 32, BufferUsage.Storage | BufferUsage.CopyDst, "items"));
        var idBuf = d.CreateBuffer(new BufferDesc(sizeof(int) * 8, BufferUsage.Storage | BufferUsage.CopyDst, "ids"));
        d.WriteBuffer<float>(items, 0, itemData);
        d.WriteBuffer<int>(idBuf, 0, ids);
        p.SetStorageBuffer("items", items);
        p.SetStorageBuffer("ids", idBuf);
        var sb = p.Layout.StorageBuffers;
        Console.WriteLine($"  STORAGE layout: {string.Join(", ", sb.Select(b => $"{b.Name}:{b.ElementType}@{b.Binding} {b.Stages} glUnit={b.GlTextureUnit}"))}");
        var expect = new Vector4[] { new(1, 2, 3, 4), new(11, 12, 13, 14), new(21, 22, 23, 24), new(31, 32, 33, 34), new(41, 42, 43, 44), new(9, -10, 11, -12), new(8, 2, 0, 0), new(-1) };
        var ring = new UniformRing(d, 1 << 16);
        var pipe = p.Pipeline(new GpuGlslProgram.PipelineState { Buffers = Array.Empty<VertexBufferLayout>(), BuffersKey = "-", ColorFormats = new[] { f.ColorFormat },
                                                                 DepthFormat = GpuFormat.Undefined, Cull = CullMode.None, Topology = PrimitiveTopology.TriangleList, DepthCompare = CompareFunction.Always });
        var enc = d.CreateCommandEncoder();
        var pass = enc.BeginRenderPass(new RenderPassDesc { Color = new[] { new ColorAttachment(f.Color.View, LoadAction.Clear, new Vector4(-9)) } });
        pass.SetPipeline(pipe); p.Bind(pass, pipe, ring, null, 0, 1); pass.Draw(3); pass.End();
        ring.Flush(); d.Submit(enc.Finish());
        var px = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector4>(d.ReadTexture(f.Color));
        int bad = 0;
        for (int x = 0; x < expect.Length; x++)
            if (Vector4.Distance(px[x], expect[x]) > 1e-4f) { bad++; Console.WriteLine($"  STORAGE mismatch px{x}: got {px[x]} want {expect[x]}"); }
        bool layoutOk = sb.Count == 2 && sb[0] is { Name: "items", Stages: ShaderStages.Vertex | ShaderStages.Fragment } && sb[1] is { Name: "ids", ElementType: "ivec4", Stages: ShaderStages.Fragment };
        Console.WriteLine($"STORAGE backend={d.Backend} checked={expect.Length} mismatches={bad} layout={(layoutOk ? "ok" : "BAD")} {(bad == 0 && layoutOk ? "PASS" : "FAIL")} errors={d.ErrorCount}");
        p.Dispose(); ring.Dispose(); items.Dispose(); idBuf.Dispose();
    }
}


/// <summary>naga, measured directly (no translator): std140 shapes read back from the GPU through shaderc's SPIR-V and
/// through naga's GLSL front end, and module acceptance of the constructs the translator rewrites.</summary>
static class NagaProbe
{
    // SPIR-V: gl_PerVertex redeclared without ClipDistance (naga 0.19 rejected the capability the default block declares);
    // naga's GLSL front end does not understand the redeclaration, so it gets the plain one
    const string VsGlsl = "#version 450\nvoid main(){ vec2 q = vec2(float((gl_VertexIndex<<1)&2), float(gl_VertexIndex&2)); gl_Position = vec4(q*2.0-1.0,0.0,1.0); }";
    const string Vs = "#version 450\nout gl_PerVertex { vec4 gl_Position; };\nvoid main(){ vec2 q = vec2(float((gl_VertexIndex<<1)&2), float(gl_VertexIndex&2)); gl_Position = vec4(q*2.0-1.0,0.0,1.0); }";
    // std140: a@0 arr@16,32,48 v2@64,80 ls@96 (stride 32: bias+0 nbias+4 radius+8 size+16) tail@160 m2@176 (cols 176, 192) end 208
    const string Fs = @"#version 450
struct L { float bias; float nbias; float radius; vec2 size; };
layout(std140, set = 0, binding = 0) uniform B { float a; float arr[3]; vec2 v2[2]; L ls[2]; float tail; };
layout(location = 0) out vec4 o;
void main() {
    int k = int(gl_FragCoord.x);
    if (k == 0) o = vec4(a, arr[0], arr[1], arr[2]);
    else if (k == 1) o = vec4(v2[0], v2[1]);
    else if (k == 2) o = vec4(ls[1].bias, ls[1].radius, ls[1].size);
    else o = vec4(tail, ls[0].nbias, 0.0, 0.0);
}";
    const string FsMat2 = @"#version 450
layout(std140, set = 0, binding = 0) uniform B { float a; float arr[3]; vec2 v2[2]; float ls[16]; float tail; mat2 m2; };
layout(location = 0) out vec4 o;
void main() { o = vec4(m2[0], m2[1]); }";

    static readonly Vector4[] Want = { new(1, 2, 3, 4), new(5, 6, 7, 8), new(9, 12, 10, 11), new(13, 14, 0, 0) };

    static byte[] Block()
    {
        var f = new float[52];
        void W(int off, params float[] v) { for (int i = 0; i < v.Length; i++) f[off / 4 + i] = v[i]; }
        W(0, 1); W(16, 2); W(32, 3); W(48, 4); W(64, 5, 6); W(80, 7, 8);
        W(96 + 4, 14);                       // ls[0].nbias
        W(128, 9); W(136, 12); W(144, 10, 11); // ls[1]: bias, radius, size
        W(160, 13);
        W(176, 15, 16); W(192, 17, 18);      // mat2 columns
        var b = new byte[f.Length * 4];
        Buffer.BlockCopy(f, 0, b, 0, b.Length);
        return b;
    }

    static string Run4(WgpuDevice d, GpuShaderModule vs, GpuShaderModule fs, int width, out Vector4[] px)
    {
        px = Array.Empty<Vector4>();
        var bgl = d.CreateBindGroupLayout(new BindGroupLayoutDesc { Entries = new[] { BindGroupLayoutEntry.Uniform(0, ShaderStage.Fragment) } });
        var pipe = d.CreateRenderPipeline(new RenderPipelineDesc
        {
            Layout = d.CreatePipelineLayout(bgl), Vertex = vs, Fragment = fs, Cull = CullMode.None,
            ColorTargets = new[] { new ColorTargetState(GpuFormat.Rgba32Float) },
        });
        var ub = d.CreateBuffer(new BufferDesc(256, BufferUsage.Uniform | BufferUsage.CopyDst));
        d.WriteBuffer(ub, 0, Block());
        var g = d.CreateBindGroup(new BindGroupDesc { Layout = bgl, Entries = new[] { BindGroupEntry.Buf(0, ub) } });
        var rt = d.CreateTexture(TextureDesc.D2(width, 1, GpuFormat.Rgba32Float, TextureUsage.RenderTarget | TextureUsage.CopySrc));
        var enc = d.CreateCommandEncoder();
        var pass = enc.BeginRenderPass(new RenderPassDesc { Color = new[] { new ColorAttachment(rt.View, LoadAction.Clear, new Vector4(-9)) } });
        pass.SetPipeline(pipe); pass.SetBindGroup(0, g); pass.Draw(3); pass.End();
        d.Submit(enc.Finish());
        px = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Vector4>(d.ReadTexture(rt)).ToArray();
        return "ok";
    }

    static string Try(Func<string> f)
    {
        try { return f(); }
        catch (Exception e) { return "REJECTED: " + Suite.Short(e.Message.Replace("Validation: Validation Error Caused by:", "")); }
    }

    static GpuShaderModule Spv(WgpuDevice d, string glsl, ShaderStage st, string label, bool optimize = true)
    {
        var spv = ShadercCompiler.CompileToSpirv(glsl, st == ShaderStage.Vertex ? GlslStage.Vertex : GlslStage.Fragment, out var log, optimize)
                  ?? throw new InvalidOperationException("shaderc: " + log);
        return d.CreateShaderModule(new ShaderModuleDesc { Stage = st, Spirv = spv, Label = label });
    }

    public static void Run(WgpuDevice d)
    {
        // 1. std140 shapes, SPIR-V path (shaderc → naga SPIR-V front end → MSL) and naga's GLSL front end
        foreach (var path in new[] { "spirv", "glsl" })
        {
            Vector4[] px = Array.Empty<Vector4>();
            string r = Try(() =>
            {
                var vs = path == "spirv" ? Spv(d, Vs, ShaderStage.Vertex, "naga.vs") : d.CreateShaderModuleGlsl(ShaderStage.Vertex, VsGlsl, "naga.vs");
                var fs = path == "spirv" ? Spv(d, Fs, ShaderStage.Fragment, "naga.fs") : d.CreateShaderModuleGlsl(ShaderStage.Fragment, Fs, "naga.fs");
                return Run4(d, vs, fs, 4, out px);
            });
            string[] shape = { "float[3]", "vec2[2]", "struct(24B)[2]", "after struct array" };
            var res = new List<string>();
            for (int i = 0; i < Math.Min(px.Length, 4); i++) res.Add($"{shape[i]}={(Vector4.Distance(px[i], Want[i]) < 1e-3f ? "ok" : "WRONG " + px[i])}");
            Console.WriteLine($"NAGA std140 path={path} {(r == "ok" ? string.Join(" ", res) : r)}");
            Vector4[] pm = Array.Empty<Vector4>();
            string rm = Try(() =>
            {
                var vs = path == "spirv" ? Spv(d, Vs, ShaderStage.Vertex, "naga.vs") : d.CreateShaderModuleGlsl(ShaderStage.Vertex, VsGlsl, "naga.vs");
                var fs = path == "spirv" ? Spv(d, FsMat2, ShaderStage.Fragment, "naga.mat2") : d.CreateShaderModuleGlsl(ShaderStage.Fragment, FsMat2, "naga.mat2");
                return Run4(d, vs, fs, 1, out pm);
            });
            Console.WriteLine($"NAGA std140 path={path} mat2={(rm == "ok" ? (Vector4.Distance(pm[0], new Vector4(15, 16, 17, 18)) < 1e-3f ? "ok" : "WRONG " + pm[0]) : rm)}");
        }

        // 2. constructs: does naga take the module (and a pipeline with WebGPU's auto layout)?
        var cases = new (string Name, string Stage, string Glsl, bool O0)[]
        {
            ("combined image sampler (sampler2D)", "fs", "#version 450\nlayout(set=1,binding=0) uniform sampler2D t;\nlayout(location=0) out vec4 o;\nvoid main(){ o = texture(t, vec2(0.5)); }", false),
            ("textureSize on a sampled image (OpImage)", "fs", "#version 450\nlayout(set=1,binding=0) uniform texture2D t;\nlayout(set=1,binding=1) uniform sampler s;\nlayout(location=0) out vec4 o;\nvoid main(){ o = vec4(vec2(textureSize(sampler2D(t, s), 0)), 0.0, 1.0); }", false),
            ("comparison sampler through a function parameter (-O0)", "fs", "#version 450\nlayout(set=1,binding=0) uniform texture2D t;\nlayout(set=1,binding=1) uniform samplerShadow s;\nlayout(location=0) out vec4 o;\nfloat sh(texture2D tt, samplerShadow ss, vec3 c){ return texture(sampler2DShadow(tt, ss), c); }\nvoid main(){ o = vec4(sh(t, s, vec3(0.5))); }", true),
            ("texture through a function parameter (-O0)", "fs", "#version 450\nlayout(set=1,binding=0) uniform texture2D t;\nlayout(set=1,binding=1) uniform sampler s;\nlayout(location=0) out vec4 o;\nvec4 tx(texture2D tt, sampler ss, vec2 c){ return texture(sampler2D(tt, ss), c); }\nvoid main(){ o = tx(t, s, vec2(0.5)); }", true),
            ("gl_ClipDistance (ClipDistances feature)", "vs", "#version 450\nout gl_PerVertex { vec4 gl_Position; float gl_ClipDistance[1]; };\nvoid main(){ gl_Position = vec4(0.0); gl_ClipDistance[0] = 1.0; }", false),
            ("default gl_PerVertex (ClipDistance capability)", "vs", "#version 450\nvoid main(){ gl_Position = vec4(0.0); gl_PointSize = 1.0; }", false),
            ("matrix vertex attribute (mat4 in)", "vs", "#version 450\nout gl_PerVertex { vec4 gl_Position; };\nlayout(location=0) in mat4 m;\nvoid main(){ gl_Position = m[3]; }", false),
            ("array varying (vec4 v[2])", "vs", "#version 450\nout gl_PerVertex { vec4 gl_Position; };\nlayout(location=0) out vec4 v[2];\nvoid main(){ v[0] = vec4(1.0); v[1] = vec4(2.0); gl_Position = vec4(0.0); }", false),
            ("bool in a uniform block", "fs", "#version 450\nlayout(std140,set=0,binding=0) uniform B { bool f; };\nlayout(location=0) out vec4 o;\nvoid main(){ o = vec4(f ? 1.0 : 0.0); }", false),
        };
        foreach (var c in cases)
        {
            var stage = c.Stage == "vs" ? ShaderStage.Vertex : ShaderStage.Fragment;
            string spv = Try(() => { using var m = Spv(d, c.Glsl, stage, "case", optimize: !c.O0); return "accepted"; });
            string gl = Try(() => { using var m = d.CreateShaderModuleGlsl(stage, c.Glsl, "case"); return "accepted"; });
            Console.WriteLine($"NAGA case \"{c.Name}\": spirv={spv} | glsl={gl}");
        }
        // 3. a vertex output the fragment stage does not read (the translator drops them; wgpu 0.19 needed a native feature)
        string unused = Try(() =>
        {
            var vs = Spv(d, "#version 450\nout gl_PerVertex { vec4 gl_Position; };\nlayout(location=0) out vec4 a;\nlayout(location=1) out vec4 b;\nvoid main(){ a = vec4(1.0); b = vec4(2.0); gl_Position = vec4(0.0); }", ShaderStage.Vertex, "unused.vs");
            var fs = Spv(d, "#version 450\nlayout(location=0) in vec4 a;\nlayout(location=0) out vec4 o;\nvoid main(){ o = a; }", ShaderStage.Fragment, "unused.fs");
            d.CreateRenderPipeline(new RenderPipelineDesc { Layout = d.CreatePipelineLayout(), Vertex = vs, Fragment = fs, ColorTargets = new[] { new ColorTargetState(GpuFormat.Rgba8Unorm) } });
            return "accepted";
        });
        Console.WriteLine($"NAGA case \"unused vertex output (pipeline)\": {unused}");
        Console.WriteLine($"NAGA done errors={d.ErrorCount}");
    }
}

/// <summary>--mode cache: GlslProgramCache's on-disk cache on a corpus. Fresh translations (no cache) are the reference;
/// then a cold pass (empty cache dir: translate + write), a warm pass (memory dropped: every program from disk), memory
/// hits, hits under another program name, option keying, delegate options and corrupt entries. Every cached result must
/// serialise (System.Text.Json, all public fields, independent of the cache's binary format) exactly like the fresh one.
/// --warm-only: one pass over an existing --cache-dir in this (fresh) process: what a second launch pays.</summary>
static class CacheSuite
{
    static readonly System.Text.Json.JsonSerializerOptions Json = new()
    {
        IncludeFields = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };
    static string Dump(TranslatedProgram p) => System.Text.Json.JsonSerializer.Serialize(p, Json);

    public static void Run(string corpus, string? cacheDir, bool warmOnly, bool keep)
    {
        var progs = Directory.GetFiles(corpus, "*.vert").OrderBy(f => f, StringComparer.Ordinal)
            .Where(v => File.Exists(Path.ChangeExtension(v, ".frag")))
            .Select(v => (Name: Path.GetFileNameWithoutExtension(v), Vs: File.ReadAllText(v), Fs: File.ReadAllText(Path.ChangeExtension(v, ".frag"))))
            .ToList();
        int n = progs.Count;
        if (n == 0) { Console.WriteLine("SHADERCACHE no programs FAIL"); return; }
        int uniq = progs.Select(p => (p.Vs, p.Fs)).Distinct().Count();   // programs with the same sources share one entry
        string dir = cacheDir ?? Path.Combine(Path.GetTempPath(), $"bdv_shadercache_test_{Environment.ProcessId}");
        GlslProgramCache.ConfigureDisk(dir);

        double Pass(Func<int, TranslatedProgram> f, List<double>? per = null, Action<int, TranslatedProgram>? check = null)
        {
            double total = 0;
            for (int i = 0; i < n; i++)
            {
                long t = Stopwatch.GetTimestamp();
                var p = f(i);
                double ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                total += ms; per?.Add(ms);
                check?.Invoke(i, p);
            }
            return total;
        }
        static double Median(List<double> l) { l.Sort(); return l.Count == 0 ? 0 : l[l.Count / 2]; }

        if (warmOnly)
        {
            GlslProgramCache.ResetStats();
            var per = new List<double>();
            double ms = Pass(i => GlslProgramCache.Translate(progs[i].Name, progs[i].Vs, progs[i].Fs, null), per);
            var s = GlslProgramCache.Stats;
            Console.WriteLine("  " + GlslProgramCache.Summary());
            int uq = progs.Select(p => (p.Vs, p.Fs)).Distinct().Count();
            Console.WriteLine($"SHADERCACHE-WARM programs={n} warm_ms={ms:F1} per_program_ms={ms / n:F3} median_ms={Median(per):F3} " +
                              $"fingerprint_ms={s.FingerprintMs:F1} disk_hits={s.DiskHits} misses={s.Misses} {(s.DiskHits == uq && s.Misses == 0 ? "PASS" : "FAIL")}");
            return;
        }

        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        var fails = new List<string>();

        // 1. reference: fresh translations, no cache (what every launch pays today)
        var fresh = new string[n];
        var perDirect = new List<double>();
        double directMs = 0;
        for (int i = 0; i < n; i++)
        {
            long t = Stopwatch.GetTimestamp();
            var p = GlslTranslator.Translate(progs[i].Name, progs[i].Vs, progs[i].Fs);
            double ms = Stopwatch.GetElapsedTime(t).TotalMilliseconds;
            directMs += ms; perDirect.Add(ms);
            fresh[i] = Dump(p);
        }
        var same = Enumerable.Repeat(true, n).ToArray();
        Action<int, TranslatedProgram> Same(string pass) => (i, p) =>
        {
            if (Dump(p) == fresh[i]) return;
            if (same[i]) fails.Add($"{pass} {progs[i].Name}");
            same[i] = false;
        };
        TranslatedProgram Cached(int i) => GlslProgramCache.Translate(progs[i].Name, progs[i].Vs, progs[i].Fs, null);

        // 2. cold: empty cache directory (translate + shaderc + write)
        GlslProgramCache.ClearMemory(); GlslProgramCache.ResetStats();
        var perCold = new List<double>();
        double coldMs = Pass(Cached, perCold, Same("cold"));
        var cold = GlslProgramCache.Stats;
        Console.WriteLine("  cold:   " + GlslProgramCache.Summary());
        // corpus entries only (later steps add a few for other options)
        long entryBytes = Directory.GetFiles(GlslProgramCache.DiskDirectory!, "*.bin").Sum(f => new FileInfo(f).Length);
        int entries = Directory.GetFiles(GlslProgramCache.DiskDirectory!, "*.bin").Length;

        // 3. warm: memory dropped, every program read from disk
        GlslProgramCache.ClearMemory(); GlslProgramCache.ResetStats();
        var perWarm = new List<double>();
        double warmMs = Pass(Cached, perWarm, Same("warm"));
        var warm = GlslProgramCache.Stats;
        Console.WriteLine("  warm:   " + GlslProgramCache.Summary());

        // 4. memory hits
        GlslProgramCache.ResetStats();
        var perMem = new List<double>();
        double memMs = Pass(Cached, perMem, Same("memory"));
        var mem = GlslProgramCache.Stats;
        int identical = same.Count(x => x);

        // 4b. concurrency: 4 threads, every program requested twice at once — warm (all from disk) and cold on a fresh
        //     directory for a subset (translations + shaderc in parallel, one translation per key)
        bool parallelOk = true;
        foreach (var coldRun in new[] { false, true })
        {
            string pdir = dir + (coldRun ? "_par" : "");
            if (coldRun) { if (Directory.Exists(pdir)) Directory.Delete(pdir, true); GlslProgramCache.ConfigureDisk(pdir); }
            GlslProgramCache.ClearMemory(); GlslProgramCache.ResetStats();
            var idx = Enumerable.Range(0, n).Where(i => !coldRun || i % 8 == 0).ToArray();
            int u = idx.Select(i => (progs[i].Vs, progs[i].Fs)).Distinct().Count();
            var bad = new System.Collections.Concurrent.ConcurrentBag<string>();
            Parallel.ForEach(idx.Concat(idx).OrderBy(i => i), new ParallelOptions { MaxDegreeOfParallelism = 4 },
                i => { if (Dump(Cached(i)) != fresh[i]) bad.Add(progs[i].Name); });
            var ps = GlslProgramCache.Stats;
            bool ok = bad.IsEmpty && (coldRun ? ps.Misses == u && ps.DiskWrites == u : ps.DiskHits == u && ps.Misses == 0) && ps.Requests == 2 * idx.Length;
            if (!ok) { parallelOk = false; fails.Add($"parallel {(coldRun ? "cold" : "warm")}: bad={bad.Count} misses={ps.Misses} hits={ps.DiskHits} mem={ps.MemoryHits} requests={ps.Requests}"); }
            if (coldRun) { GlslProgramCache.ConfigureDisk(dir); try { Directory.Delete(pdir, true); } catch { } }
        }

        // 5. hits under another name == a fresh translation under that name (the name is not part of the key)
        GlslProgramCache.ClearMemory();
        int renamedOk = 0, renamedN = 0;
        for (int i = 0; i < n; i += Math.Max(1, n / 16))
        {
            string nn = progs[i].Name + ".renamed";
            renamedN++;
            if (Dump(GlslProgramCache.Translate(nn, progs[i].Vs, progs[i].Fs, null)) == Dump(GlslTranslator.Translate(nn, progs[i].Vs, progs[i].Fs))) renamedOk++;
            else fails.Add("renamed " + nn);
        }

        // 6. corrupt entries (truncated, a flipped byte, garbage, empty) are ignored, deleted and rewritten
        var files = Directory.GetFiles(GlslProgramCache.DiskDirectory!, "*.bin").OrderBy(f => f, StringComparer.Ordinal).Take(4).ToArray();
        if (files.Length == 4)
        {
            var b0 = File.ReadAllBytes(files[0]); File.WriteAllBytes(files[0], b0[..(b0.Length / 2)]);
            var b1 = File.ReadAllBytes(files[1]); b1[b1.Length - 7] ^= 0x5A; File.WriteAllBytes(files[1], b1);
            File.WriteAllBytes(files[2], System.Text.Encoding.UTF8.GetBytes("not a cache entry"));
            File.WriteAllBytes(files[3], Array.Empty<byte>());
        }
        GlslProgramCache.ClearMemory(); GlslProgramCache.ResetStats();
        var all = new bool[n];
        Pass(Cached, null, (i, p) => all[i] = Dump(p) == fresh[i]);
        var cor = GlslProgramCache.Stats;
        bool corruptOk = files.Length == 4 && cor.Corrupt == 4 && cor.Misses == 4 && cor.DiskHits == uniq - 4 && all.All(x => x) && files.All(f => new FileInfo(f).Length > 100);
        if (!corruptOk) fails.Add($"corrupt: corrupt={cor.Corrupt} misses={cor.Misses} hits={cor.DiskHits} identical={all.Count(x => x)}");

        // 7. options are part of the key: other options never get the default's entry (memory or disk)
        var (n0, v0, f0) = progs[0];
        bool keyed = true;
        foreach (var o in new[] { new GlslTranslateOptions { CompileSpirv = false }, new GlslTranslateOptions { Optimize = !GlslTranslateOptions.Default.Optimize }, new GlslTranslateOptions { FlipY = false },
                                  new GlslTranslateOptions { RemapDepth = false }, new GlslTranslateOptions { DropUnusedVaryings = false } })
        {
            var a = GlslProgramCache.Translate(n0, v0, f0, o);
            if (Dump(a) != Dump(GlslTranslator.Translate(n0, v0, f0, o))) { keyed = false; fails.Add("keyed " + Short(o)); }
        }
        if (GlslProgramCache.Translate(n0, v0, f0, new GlslTranslateOptions { CompileSpirv = false }).SpirvVertex != null) { keyed = false; fails.Add("keyed: CompileSpirv=false got SPIR-V"); }

        // 8. delegate options: memory only without a salt, on disk with one
        GlslProgramCache.ResetStats();
        Func<string, UniformFrequency> cls = nm => nm.StartsWith("u_") ? UniformFrequency.Material : UniformClassifier.Default(nm);
        var plain = new GlslTranslateOptions { Classify = cls };
        var a1 = GlslProgramCache.Translate(n0, v0, f0, plain);
        var a2 = GlslProgramCache.Translate(n0, v0, f0, plain);
        long writesNoSalt = GlslProgramCache.Stats.DiskWrites, memNoSalt = GlslProgramCache.Stats.MemoryHits;
        var salted = new GlslTranslateOptions { Classify = cls, CacheSalt = "cache-test-v1" };
        var a3 = GlslProgramCache.Translate(n0, v0, f0, salted);
        bool delegates = writesNoSalt == 0 && memNoSalt == 1 && GlslProgramCache.Stats.DiskWrites == 1
                         && Dump(a1) == Dump(GlslTranslator.Translate(n0, v0, f0, plain)) && Dump(a3) == Dump(a1)
                         && Dump(GlslProgramCache.Translate(n0, v0, f0, new GlslTranslateOptions { Classify = nm => UniformFrequency.Material })) == Dump(GlslTranslator.Translate(n0, v0, f0, new GlslTranslateOptions { Classify = nm => UniformFrequency.Material }));
        if (!delegates) fails.Add($"delegates: writesNoSalt={writesNoSalt} memHits={memNoSalt} writesSalted={GlslProgramCache.Stats.DiskWrites}");

        var fp = GlslProgramCache.Fingerprint;
        Console.WriteLine($"  fingerprint {fp.Hex[..16]}: {fp.Types} types, {fp.Methods} methods, {fp.IlBytes} IL bytes, {fp.Ms:F1} ms; external refs: {(fp.External.Count == 0 ? "none" : string.Join(", ", fp.External))}; not covered: {string.Join(" ", GlslTranslatorFingerprint.NotCovered())}");
        Console.WriteLine($"  dir {GlslProgramCache.DiskDirectory}: {entries} entries, {entryBytes / 1024.0 / 1024.0:F1} MB ({entryBytes / 1024.0 / Math.Max(1, entries):F0} KB each)");
        Console.WriteLine($"  per program (ms): direct {directMs / n:F2} (median {Median(perDirect):F2}), cold {coldMs / n:F2} (median {Median(perCold):F2}), " +
                          $"warm {warmMs / n:F3} (median {Median(perWarm):F3}), memory {memMs / n:F3}; warm load {warm.LoadMs / Math.Max(1, warm.DiskHits):F3} + key {warm.KeyMs / n:F3}");
        foreach (var f in fails.Take(10)) Console.WriteLine("  FAIL " + f);
        bool pass = identical == n && cold.Misses == uniq && cold.DiskWrites == uniq && warm.DiskHits == uniq && warm.Misses == 0 && mem.MemoryHits == n
                    && renamedOk == renamedN && keyed && delegates && corruptOk && parallelOk;
        Console.WriteLine($"SHADERCACHE programs={n} unique={uniq} direct_ms={directMs:F0} cold_ms={coldMs:F0} warm_ms={warmMs:F1} memory_ms={memMs:F1} speedup={directMs / Math.Max(1e-3, warmMs):F0}x " +
                          $"identical={identical}/{n} renamed={renamedOk}/{renamedN} parallel={(parallelOk ? "ok" : "BAD")} keyed={(keyed ? "ok" : "BAD")} delegates={(delegates ? "ok" : "BAD")} corrupt={(corruptOk ? "ok" : "BAD")} " +
                          $"fingerprint_ms={fp.Ms:F1} warm_per_program_ms={warmMs / n:F3} {(pass ? "PASS" : "FAIL")}");
        if (!keep && cacheDir == null) try { Directory.Delete(dir, true); } catch { }
    }

    static string Short(GlslTranslateOptions o) => $"spv={o.CompileSpirv} opt={o.Optimize} flip={o.FlipY} depth={o.RemapDepth} drop={o.DropUnusedVaryings}";
}

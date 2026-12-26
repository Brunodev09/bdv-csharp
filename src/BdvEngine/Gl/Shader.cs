using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>A GL-style GLSL program (vertex + fragment, loose uniforms, samplers on texture units). On OpenGL it is a GL
/// program; on WebGPU ([webgpu] phase B) the same sources are translated once (lazily, at first use; disk-cached) into a
/// <see cref="Rhi.Shaders.GpuGlslProgram"/> that keeps GL's model — <see cref="Use"/> binds it in <see cref="Gfx.Ctx"/>,
/// <c>SetUniform</c> writes its uniform blocks — so subclasses run on either backend unchanged (<see cref="IUniformTarget"/>).</summary>
public abstract class Shader : IDisposable, IUniformTarget
{
    private readonly GL _gl;
    private uint _program;
    private readonly Dictionary<string, int> _uniforms = new();
    private readonly Dictionary<string, int> _attributes = new();

    public string Name
    {
        get;
    }
    /// <summary>The GL for uniform uploads (counted by <see cref="RenderStats"/>).</summary>
    private GL GlU
    {
        get
        {
            RenderStats.Uniform();
            return _gl;
        }
    }

    protected Shader(string name)
    {
        Name = name;
        _gl = Gfx.Gl;
    }

    // ── [webgpu] the RHI program (WebGPU backend) ──
    private bool _rhiMode;
    private string? _rhiVs, _rhiFs;
    private Rhi.Shaders.GpuGlslProgram? _rhiProgram;
    private bool _rhiFailed;

    /// <summary>[webgpu] The translated program on the WebGPU backend (created at first use), or null on GL / when the
    /// program does not translate (its draws are skipped; reported once).</summary>
    internal Rhi.Shaders.GpuGlslProgram? RhiProgram
    {
        get
        {
            if (_rhiProgram != null || _rhiFailed || !_rhiMode)
                return _rhiProgram;
            try
            {
                var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                // [malleus-perf] a program the pipeline precache already made (its pipelines with it), else a new one
                if (Graphics.OverdrawCount.On && Graphics.OverdrawCount.WrapFragment(_rhiFs!) is { } odFs)   // [malleus-perf2] BDV_OVERDRAW (measurement only)
                    _rhiProgram = Rhi.Shaders.GpuGlslProgram.Create(Gfx.Rhi!.Device, Name, _rhiVs!, odFs);
                else
                    _rhiProgram = Rhi.Shaders.PipelinePrecache.Take(Name, _rhiVs!, _rhiFs!) ?? Rhi.Shaders.GpuGlslProgram.Create(Gfx.Rhi!.Device, Name, _rhiVs!, _rhiFs!);
                double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                RhiShaderStats.Programs++;
                RhiShaderStats.Milliseconds += ms;
                if (RhiShaderStats.Log)
                    Console.WriteLine($"[webgpu] shader {Name}: {ms:F1} ms");
            }
            catch (Exception e)
            {
                _rhiFailed = true;
                RhiShaderStats.Failed++;
                string first = e.Message.Split('\n')[0];
                if (first.StartsWith("[webgpu] texture budget: ", StringComparison.Ordinal))
                {
                    // [integration] the budget line as it is (+ this program's frame variant)
                    SurfaceFrame.OverBudget++;
                    Console.WriteLine(VariantTag != null ? first.Replace($"program '{Name}' ", $"program '{Name}' [{VariantTag}] ") : first);
                }
                else
                    Console.WriteLine($"[webgpu] shader '{Name}' does not run on WebGPU (its draws are skipped): {first}");
            }
            return _rhiProgram;
        }
    }

    /// <summary>[wyrdmark-perf-render] WebGPU: make this program (with a pipeline per state) on a worker thread before its first
    /// use (<see cref="Rhi.Shaders.PipelinePrecache.Prepare"/>); true once nothing is left to compile on the main thread for it.
    /// GL: false (GL links at creation, on the calling thread: a caller switching programs to save GPU time stays put).</summary>
    internal bool PrepareInBackground(IReadOnlyList<Rhi.Shaders.GpuGlslProgram.PipelineState> states)
    {
        if (!_rhiMode || Gfx.Rhi == null)
            return false;
        if (_rhiProgram != null || _rhiFailed)
            return true;
        return Rhi.Shaders.PipelinePrecache.Prepare(Gfx.Rhi.Device, Name, _rhiVs!, _rhiFs!, states);
    }
    /// <summary>[wyrdmark-perf-render] The pipeline states this program was drawn with so far (null: not created yet / GL).</summary>
    internal IReadOnlyList<Rhi.Shaders.GpuGlslProgram.PipelineState>? DrawnStates => _rhiProgram?.States;

    /// <summary>[integration] Diagnostics: the program's variant (a surface program's frame configuration,
    /// <see cref="SurfaceFrame.Tag"/>), named next to <see cref="Name"/> in budget reports.</summary>
    internal string? VariantTag;

    /// <summary>[integration] GL: the program exceeded the texture budget (<see cref="SamplerBudget"/>) — reported once, and
    /// its draws are skipped: it binds a no-op stand-in program whose vertices all land outside the clip volume.</summary>
    internal bool Skipped => _glSkip;
    private bool _glSkip;
    private static uint s_skipProgram;

    private uint SkipProgram()
    {
        if (s_skipProgram != 0)
            return s_skipProgram;
        uint vs = Compile(ShaderType.VertexShader, "#version 410 core\nvoid main() { gl_Position = vec4(2.0, 2.0, 2.0, 1.0); }");
        uint fs = Compile(ShaderType.FragmentShader, "#version 410 core\nout vec4 bdvSkip;\nvoid main() { discard; }");
        uint p = _gl.CreateProgram();
        _gl.AttachShader(p, vs);
        _gl.AttachShader(p, fs);
        _gl.LinkProgram(p);
        _gl.DetachShader(p, vs);
        _gl.DetachShader(p, fs);
        _gl.DeleteShader(vs);
        _gl.DeleteShader(fs);
        return s_skipProgram = p;
    }

    private void SkipDraws(string report)
    {
        _glSkip = true;
        LenientUniforms = true;   // every uniform write is a no-op on the stand-in
        SurfaceFrame.OverBudget++;
        Console.WriteLine(report);
        _program = SkipProgram();
    }

    public void Use()
    {
        if (_rhiMode)
        {
            Gfx.Rhi?.UseProgram(this);
            RenderStats.UseProgram(Name, false);
            Mesh.ActiveLayout = AttributeLayout;
            return;
        }
        // [perf] skip re-binding the bound program (every program bind goes through here; ImGui's own binds invalidate)
        if (_program != s_current)
        {
            _gl.UseProgram(_program);
            s_current = _program;
            RenderStats.UseProgram(Name, false);
        }
        else
            RenderStats.UseProgram(Name, true);
        Mesh.ActiveLayout = AttributeLayout;   // [attributes] meshes re-point custom attributes to this program's layout
    }

    /// <summary>[perf] The program bound by the last <see cref="Use"/> (uint.MaxValue = unknown).</summary>
    private static uint s_current = uint.MaxValue;
    /// <summary>[perf] Forget which program is bound — call after GL code outside <see cref="Shader"/> bound one (ImGui).</summary>
    public static void InvalidateCurrentProgram() => s_current = uint.MaxValue;

    /// <summary>[attributes] Custom vertex attributes this program reads (null for programs with none). See
    /// <see cref="BdvEngine.AttributeLayout"/>.</summary>
    internal AttributeLayout? AttributeLayout;

    public int GetAttribLocation(string name)
    {
        if (_rhiMode)
        {
            foreach (var vi in RhiProgram?.Layout.VertexInputs ?? new())
                if (vi.Name == name)
                    return vi.Location;
            throw new InvalidOperationException($"Shader '{Name}': attribute '{name}' not found.");
        }
        if (_attributes.TryGetValue(name, out var loc))
            return loc;
        loc = _gl.GetAttribLocation(_program, name);
        if (loc < 0)
            throw new InvalidOperationException(
            $"Shader '{Name}': attribute '{name}' not found.");
        _attributes[name] = loc;
        return loc;
    }

    /// <summary>When true, setting a uniform the program doesn't contain is a silent no-op instead
    /// of an error. The generated mesh shaders turn this on: one binding routine serves every shader
    /// family, and the GLSL compiler strips whatever a given family doesn't read (an unlit surface
    /// has no lights). GL defines a uniform write to location -1 as a no-op.</summary>
    protected bool LenientUniforms
    {
        get; set;
    }

    public int GetUniformLocation(string name)
    {
        if (_rhiMode)
        {
            // [webgpu] no GL locations: report presence (1) or absence (-1, or an error as on GL)
            if (RhiProgram is { } rp && rp.Handle(name).Valid)
                return 1;
            if (LenientUniforms || RhiProgram == null)
                return -1;
            throw new InvalidOperationException($"Shader '{Name}': uniform '{name}' not found.");
        }
        if (_uniforms.TryGetValue(name, out var loc))
            return loc;
        loc = _gl.GetUniformLocation(_program, name);
        if (loc < 0 && LenientUniforms)
        {
            _uniforms[name] = -1;
            return -1;
        }
        if (loc < 0)
            throw new InvalidOperationException(
            $"Shader '{Name}': uniform '{name}' not found.");
        _uniforms[name] = loc;
        return loc;
    }

    public void SetUniform(string name, int v)
    {
        if (_rhiMode)
        {
            RhiProgram?.SetUniform(name, v);
            return;
        }
        GlU.Uniform1(GetUniformLocation(name), v);
    }
    public void SetUniform(string name, float v)
    {
        if (_rhiMode)
        {
            RhiProgram?.SetUniform(name, v);
            return;
        }
        GlU.Uniform1(GetUniformLocation(name), v);
    }
    public void SetUniform(string name, Vector2 v)
    {
        if (_rhiMode)
        {
            RhiProgram?.SetUniform(name, v);
            return;
        }
        GlU.Uniform2(GetUniformLocation(name), v.X, v.Y);
    }
    public void SetUniform(string name, Vector3 v)
    {
        if (_rhiMode)
        {
            RhiProgram?.SetUniform(name, v);
            return;
        }
        GlU.Uniform3(GetUniformLocation(name), v.X, v.Y, v.Z);
    }
    public void SetUniform(string name, Vector4 v)
    {
        if (_rhiMode)
        {
            RhiProgram?.SetUniform(name, v);
            return;
        }
        GlU.Uniform4(GetUniformLocation(name), v.X, v.Y, v.Z, v.W);
    }
    public unsafe void SetUniform(string name, Matrix4x4 m)
    {
        if (_rhiMode)
        {
            RhiProgram?.SetUniform(name, in m);
            return;
        }
        // System.Numerics row-vector matrices in row-major memory are byte-equivalent
        // to GLSL column-vector matrices in column-major memory. No transpose needed.
        GlU.UniformMatrix4(GetUniformLocation(name), 1, false, (float*)&m);
    }

    // ── [webgpu] cached uniform locations (both backends): resolve a name once, set by location on hot paths ──

    /// <summary>A uniform resolved once (<see cref="Uniform"/>): the GL location, or the WebGPU program's handle. Setting
    /// through it skips the per-call name lookup (the same GL calls as the name-based setters).</summary>
    public readonly struct Location
    {
        internal readonly int Gl;
        internal readonly Rhi.Shaders.GpuGlslProgram.UniformHandle Handle;
        internal readonly Rhi.Shaders.GpuGlslProgram? Program;
        internal Location(int gl, Rhi.Shaders.GpuGlslProgram? p, Rhi.Shaders.GpuGlslProgram.UniformHandle h)
        {
            Gl = gl;
            Program = p;
            Handle = h;
        }
    }

    /// <summary>Resolve <paramref name="name"/> for the <c>SetUniform(in Location, …)</c> overloads (the same lookup and the
    /// same "not found" rule as the name-based setters).</summary>
    public Location Uniform(string name)
    {
        if (_rhiMode)
        {
            var p = RhiProgram;
            return new Location(-1, p, p?.Handle(name) ?? Rhi.Shaders.GpuGlslProgram.UniformHandle.None);
        }
        return new Location(GetUniformLocation(name), null, default);
    }

    public void SetUniform(in Location u, int v)
    {
        if (u.Program != null)
            u.Program.SetUniform(u.Handle, v);
        else if (!_rhiMode)
            GlU.Uniform1(u.Gl, v);
    }
    public void SetUniform(in Location u, float v)
    {
        if (u.Program != null)
            u.Program.SetUniform(u.Handle, v);
        else if (!_rhiMode)
            GlU.Uniform1(u.Gl, v);
    }
    public void SetUniform(in Location u, Vector2 v)
    {
        if (u.Program != null)
            u.Program.SetUniform(u.Handle, v);
        else if (!_rhiMode)
            GlU.Uniform2(u.Gl, v.X, v.Y);
    }
    public void SetUniform(in Location u, Vector3 v)
    {
        if (u.Program != null)
            u.Program.SetUniform(u.Handle, v);
        else if (!_rhiMode)
            GlU.Uniform3(u.Gl, v.X, v.Y, v.Z);
    }
    public void SetUniform(in Location u, Vector4 v)
    {
        if (u.Program != null)
            u.Program.SetUniform(u.Handle, v);
        else if (!_rhiMode)
            GlU.Uniform4(u.Gl, v.X, v.Y, v.Z, v.W);
    }
    public unsafe void SetUniform(in Location u, in Matrix4x4 m)
    {
        if (u.Program != null)
        {
            u.Program.SetUniform(u.Handle, m);
            return;
        }
        if (_rhiMode)
            return;
        fixed (Matrix4x4* p = &m)
            GlU.UniformMatrix4(u.Gl, 1, false, (float*)p);
    }

    /// <summary>[webgpu] Like <see cref="Uniform"/>, but a uniform the program lacks resolves to a no-op location (GL's
    /// -1) instead of throwing — for code that enumerates a program's uniforms (<see cref="ActiveUniforms"/>).</summary>
    public Location UniformIfPresent(string name)
    {
        if (_rhiMode)
        {
            var p = RhiProgram;
            return new Location(-1, p, p?.Handle(name) ?? Rhi.Shaders.GpuGlslProgram.UniformHandle.None);
        }
        if (_uniforms.TryGetValue(name, out var loc))
            return new Location(loc, null, default);
        loc = _gl.GetUniformLocation(_program, name);
        _uniforms[name] = loc;
        return new Location(loc, null, default);
    }

    /// <summary>True when <paramref name="u"/> names a uniform of the program (GL location ≥ 0 / a valid WebGPU handle).</summary>
    public static bool IsPresent(in Location u) => u.Program != null ? u.Handle.Valid : u.Gl >= 0;

    // ── [webgpu] wave 2: arrays and matrices by location (glUniform*v / glUniformMatrix*v), both backends ──

    /// <summary><c>glUniform{components}fv(loc, count, v)</c>: <paramref name="count"/> elements of
    /// <paramref name="components"/> (1–4) floats into the array starting at <paramref name="u"/> (resolve
    /// <c>"name[0]"</c> or <c>"name[k]"</c>).</summary>
    public unsafe void SetUniformFloats(in Location u, float* v, int components, int count)
    {
        if (count <= 0)
            return;
        if (u.Program != null)
        {
            u.Program.SetUniformFloats(u.Handle, v, components, count);
            return;
        }
        if (_rhiMode || u.Gl < 0)
            return;
        switch (components)
        {
            case 1:
                GlU.Uniform1(u.Gl, (uint)count, v);
                break;
            case 2:
                GlU.Uniform2(u.Gl, (uint)count, v);
                break;
            case 3:
                GlU.Uniform3(u.Gl, (uint)count, v);
                break;
            default:
                GlU.Uniform4(u.Gl, (uint)count, v);
                break;
        }
    }

    /// <summary><c>glUniform{components}iv(loc, count, v)</c> (ints, bools, sampler units).</summary>
    public unsafe void SetUniformInts(in Location u, int* v, int components, int count)
    {
        if (count <= 0)
            return;
        if (u.Program != null)
        {
            u.Program.SetUniformInts(u.Handle, v, components, count);
            return;
        }
        if (_rhiMode || u.Gl < 0)
            return;
        switch (components)
        {
            case 1:
                GlU.Uniform1(u.Gl, (uint)count, v);
                break;
            case 2:
                GlU.Uniform2(u.Gl, (uint)count, v);
                break;
            case 3:
                GlU.Uniform3(u.Gl, (uint)count, v);
                break;
            default:
                GlU.Uniform4(u.Gl, (uint)count, v);
                break;
        }
    }

    /// <summary><c>glUniformMatrix{columns}fv(loc, count, false, v)</c>: column-major mat2 / mat3 / mat4 values
    /// (<paramref name="columns"/>² floats each).</summary>
    public unsafe void SetUniformMatrices(in Location u, float* v, int columns, int count)
    {
        if (count <= 0)
            return;
        if (u.Program != null)
        {
            u.Program.SetUniformMatrices(u.Handle, v, columns, count);
            return;
        }
        if (_rhiMode || u.Gl < 0)
            return;
        switch (columns)
        {
            case 2:
                GlU.UniformMatrix2(u.Gl, (uint)count, false, v);
                break;
            case 3:
                GlU.UniformMatrix3(u.Gl, (uint)count, false, v);
                break;
            default:
                GlU.UniformMatrix4(u.Gl, (uint)count, false, v);
                break;
        }
    }

    /// <summary>A uniform of the program as GL's active-uniform query reports it.</summary>
    public readonly record struct ActiveUniform(string Name, GLEnum Type, int Size);

    /// <summary>[webgpu] The program's uniforms: GL's active uniforms (<c>glGetActiveUniform</c>: arrays named
    /// <c>name[0]</c> with their size) on GL; on WebGPU the translated layout's (which also lists declared uniforms GL's
    /// linker would drop as unused). Locations: <see cref="UniformIfPresent"/>.</summary>
    public IReadOnlyList<ActiveUniform> ActiveUniforms()
    {
        var list = new List<ActiveUniform>();
        if (_rhiMode)
        {
            if (RhiProgram is { } rp)
                foreach (var (n, t, s) in rp.ActiveUniforms())
                    list.Add(new ActiveUniform(n, GlslTypeEnum(t), s));
            return list;
        }
        _gl.GetProgram(_program, ProgramPropertyARB.ActiveUniforms, out int count);
        for (uint i = 0; i < count; i++)
        {
            string name = _gl.GetActiveUniform(_program, i, out int size, out UniformType type);
            list.Add(new ActiveUniform(name, (GLEnum)type, size));
        }
        return list;
    }

    private static GLEnum GlslTypeEnum(string t) => t switch
    {
        "float" => GLEnum.Float,
        "vec2" => GLEnum.FloatVec2,
        "vec3" => GLEnum.FloatVec3,
        "vec4" => GLEnum.FloatVec4,
        "int" => GLEnum.Int,
        "ivec2" => GLEnum.IntVec2,
        "ivec3" => GLEnum.IntVec3,
        "ivec4" => GLEnum.IntVec4,
        "uint" => GLEnum.UnsignedInt,
        "uvec2" => GLEnum.UnsignedIntVec2,
        "uvec3" => GLEnum.UnsignedIntVec3,
        "uvec4" => GLEnum.UnsignedIntVec4,
        "bool" => GLEnum.Bool,
        "bvec2" => GLEnum.BoolVec2,
        "bvec3" => GLEnum.BoolVec3,
        "bvec4" => GLEnum.BoolVec4,
        "mat2" => GLEnum.FloatMat2,
        "mat3" => GLEnum.FloatMat3,
        "mat4" => GLEnum.FloatMat4,
        "sampler2D" => GLEnum.Sampler2D,
        "sampler3D" => GLEnum.Sampler3D,
        "samplerCube" => GLEnum.SamplerCube,
        "sampler2DShadow" => GLEnum.Sampler2DShadow,
        "sampler2DArray" => GLEnum.Sampler2DArray,
        "sampler2DArrayShadow" => GLEnum.Sampler2DArrayShadow,
        "samplerCubeShadow" => GLEnum.SamplerCubeShadow,
        "isampler2D" => GLEnum.IntSampler2D,
        "usampler2D" => GLEnum.UnsignedIntSampler2D,
        "isampler2DArray" => GLEnum.IntSampler2DArray,
        "usampler2DArray" => GLEnum.UnsignedIntSampler2DArray,
        "isampler3D" => GLEnum.IntSampler3D,
        "samplerBuffer" => GLEnum.SamplerBuffer,
        "isamplerBuffer" => GLEnum.IntSamplerBuffer,
        "usamplerBuffer" => GLEnum.UnsignedIntSamplerBuffer,
        _ => GLEnum.FloatVec4,
    };

    /// <summary>Per-program caches of resolved locations for engine code (one object per family, built on first use).</summary>
    internal object? LocationCache;

    /// <summary>Upload <paramref name="count"/> matrices into a <c>mat4 name[N]</c> array in one call
    /// (pass the array's element-0 name, e.g. <c>"u_joints[0]"</c>). No per-element lookups or strings.</summary>
    public unsafe void SetUniformArray(string firstElementName, Matrix4x4[] values, int count)
    {
        if (count <= 0)
            return;
        if (_rhiMode)
        {
            RhiProgram?.SetUniformArray(firstElementName, values, count);
            return;
        }
        fixed (Matrix4x4* p = values)
            GlU.UniformMatrix4(GetUniformLocation(firstElementName), (uint)Math.Min(count, values.Length), false, (float*)p);
    }

    /// <summary>[malleus-people] Upload <paramref name="count"/> vec4s into a <c>vec4 name[N]</c> array in one call (pass the
    /// element-0 name, e.g. <c>"uPal[0]"</c>): material palettes, morph weights. No per-element lookups or strings.</summary>
    public unsafe void SetUniformArray(string firstElementName, Vector4[] values, int count)
    {
        if (count <= 0)
            return;
        if (_rhiMode)
        {
            RhiProgram?.SetUniformArray(firstElementName, values, count);
            return;
        }
        int loc = GetUniformLocation(firstElementName);
        if (loc < 0)
            return;
        fixed (Vector4* p = values)
            GlU.Uniform4(loc, (uint)Math.Min(count, values.Length), (float*)p);
    }

    protected void Load(string vertexSource, string fragmentSource)
    {
        fragmentSource = VolumetricFog.Define(fragmentSource);   // [wyrdmark-post] programs that fog read the froxel volume
        fragmentSource = SurfaceDetail.Define(fragmentSource);   // [upscale] sharper mips in an upscaled frame
        fragmentSource = BouncedLight.Define(fragmentSource);   // [bounce]
        Rhi.ShaderCorpus.Record(Name, vertexSource, fragmentSource);   // [webgpu] BDV_DUMP_GLSL=dir: the translator's test corpus
        LocationCache = null;
        if (Gfx.IsRhi)
        {
            // [webgpu] translated at first use (most programs a game constructs are never drawn on a given run)
            _rhiMode = true;
            _rhiVs = vertexSource;
            _rhiFs = fragmentSource;
            _rhiProgram?.Dispose();
            _rhiProgram = null;
            _rhiFailed = false;
            return;
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (_glSkip)
        {
            _glSkip = false;
            _program = 0;
        }
        // [integration] the texture budget, checked before the driver links: the census names the material's and the frame's
        // samplers. The driver has the last word (a census over the limit that still links is used as is): an over-budget
        // program never throws — one clear line, and its draws are skipped
        string? over = SamplerBudget.CheckGl(_gl, Name, VariantTag, vertexSource, fragmentSource);
        uint vs = Compile(ShaderType.VertexShader, vertexSource);
        uint fs = Compile(ShaderType.FragmentShader, fragmentSource);

        _program = _gl.CreateProgram();
        _gl.AttachShader(_program, vs);
        _gl.AttachShader(_program, fs);
        _gl.LinkProgram(_program);
        _gl.GetProgram(_program, ProgramPropertyARB.LinkStatus, out int linked);
        if (linked == 0)
        {
            string log = _gl.GetProgramInfoLog(_program);
            _gl.DeleteShader(vs);
            _gl.DeleteShader(fs);
            _gl.DeleteProgram(_program);
            _program = 0;
            if (over != null || SamplerBudget.IsBudgetLinkError(log))
            {
                SkipDraws(over ?? $"[gl] texture budget: program '{Name}'{(VariantTag != null ? $" [{VariantTag}]" : "")} does not link ({log.Trim().Split('\n')[0]}); its draws are skipped");
                return;
            }
            throw new Exception($"Shader '{Name}' link error: {log}");
        }

        _gl.DetachShader(_program, vs);
        _gl.DetachShader(_program, fs);
        _gl.DeleteShader(vs);
        _gl.DeleteShader(fs);
        GlShaderStats.Programs++;
        GlShaderStats.Milliseconds += System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        if (SamplerBudget.Record)
            SamplerBudget.Add($"gl {Name}{(VariantTag != null ? $" [{VariantTag}]" : "")}: {ActiveSamplerCount()} active samplers (fragment {SamplerBudget.Count(GlslActive.Samplers(GlslActive.Text(fragmentSource)))}, vertex {SamplerBudget.Count(GlslActive.Samplers(GlslActive.Text(vertexSource)))})");
    }

    /// <summary>[integration] The linked program's active sampler uniforms (array elements counted), as GL reports them.</summary>
    internal int ActiveSamplerCount()
    {
        if (_rhiMode || _program == 0 || _glSkip)
            return 0;
        _gl.GetProgram(_program, ProgramPropertyARB.ActiveUniforms, out int n);
        int samplers = 0;
        for (uint i = 0; i < n; i++)
        {
            _gl.GetActiveUniform(_program, i, out int size, out UniformType type);
            if (IsSamplerType((int)type))
                samplers += Math.Max(1, size);
        }
        return samplers;
    }

    private static bool IsSamplerType(int t) =>
        t is >= 0x8B5D and <= 0x8B64      // GL_SAMPLER_1D … GL_SAMPLER_2D_RECT_SHADOW
        || t is >= 0x8DC0 and <= 0x8DD8   // array / buffer / cube shadow / integer samplers
        || t is 0x900C or 0x900D or 0x900E or 0x900F   // cube map arrays
        || t is >= 0x9108 and <= 0x910D;  // multisample samplers

    private uint Compile(ShaderType type, string source)
    {
        uint id = _gl.CreateShader(type);
        _gl.ShaderSource(id, source);
        _gl.CompileShader(id);
        _gl.GetShader(id, ShaderParameterName.CompileStatus, out int compiled);
        if (compiled == 0)
        {
            string log = _gl.GetShaderInfoLog(id);
            _gl.DeleteShader(id);
            throw new Exception($"Shader '{Name}' {type} compile error: {log}");
        }
        return id;
    }

    public void Dispose()
    {
        if (_rhiMode)
        {
            if (Gfx.Rhi?.Program == this)
                Gfx.Rhi.UseProgram(null);
            _rhiProgram?.Dispose();
            _rhiProgram = null;
            return;
        }
        if (_program != 0 && _program == s_current)
            s_current = uint.MaxValue;
        if (_program != 0 && _program != s_skipProgram)
            _gl.DeleteProgram(_program);
        _program = 0;
    }
}

/// <summary>[integration] GL program counters: programs compiled + linked and the milliseconds it took (compile cost
/// measurements; WebGPU's are <see cref="RhiShaderStats"/>).</summary>
public static class GlShaderStats
{
    public static int Programs;
    public static double Milliseconds;
}

/// <summary>[webgpu] Translation counters of engine programs on the WebGPU backend (<c>BDV_SHADER_LOG=1</c> prints each).</summary>
public static class RhiShaderStats
{
    public static int Programs, Failed;
    public static double Milliseconds;
    public static bool Log = Environment.GetEnvironmentVariable("BDV_SHADER_LOG") == "1";
}

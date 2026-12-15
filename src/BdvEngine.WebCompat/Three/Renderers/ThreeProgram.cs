using System.Numerics;
using Silk.NET.OpenGL;
using EMaterial = BdvEngine.Material;
using ETexture = BdvEngine.Texture;
using NVector3 = System.Numerics.Vector3;
using NVector2 = System.Numerics.Vector2;
using NVector4 = System.Numerics.Vector4;

namespace BdvEngine.Three.Renderers;

/// <summary>What an engine material stands for: one three material (+ the per-object state three keeps on the object:
/// receiveShadow, sprite center).</summary>
internal sealed class EngineMatInfo
{
    public MaterialBridge Bridge = null!;
    public bool ReceiveShadow;
    public Vector2? SpriteCenter;
    public int BoundFrame = -1;
}

/// <summary>One three program (a cache key): the unresolved, onBeforeCompile-edited sources and its lazily compiled
/// engine variants (static / instanced / skinned). Programs with user GLSL (ShaderMaterial, onBeforeCompile) instance
/// only on InstancedMesh, never in the engine's automatic batches.</summary>
internal sealed class ProgramSet : IDisposable
{
    private static readonly Dictionary<string, ProgramSet> _cache = new();
    public readonly string Key;
    public readonly ProgramParams Params;
    public readonly string VertexSource, FragmentSource;
    public readonly bool UserGlsl;
    public readonly string Name;
    private ThreeStaticProgram? _static;
    private ThreeInstancedProgram? _instanced;
    private ThreeSkinnedProgram? _skinned;
    private bool _instFailed, _skinFailed;
    private ThreeBatchedProgram? _batchedObjects, _batchedInstances;   // [batching]
    private bool _batchedObjectsFailed, _batchedInstancesFailed;

    private ProgramSet(string key, ProgramParams p, string vs, string fs, bool userGlsl, string name)
    {
        Key = key;
        Params = p;
        VertexSource = vs;
        FragmentSource = fs;
        UserGlsl = userGlsl;
        Name = name;
    }

    public static ProgramSet Get(string key, ProgramParams p, string vs, string fs, bool userGlsl, string name)
    {
        if (_cache.TryGetValue(key, out var s))
            return s;
        s = new ProgramSet(key, p, vs, fs, userGlsl, name);
        _cache[key] = s;
        return s;
    }
    public static int Count => _cache.Count;
    private static readonly Dictionary<ProgramSet, RendererInfo.ProgramInfo> _infos = new();
    /// <summary>renderer.info.programs (stable objects per program).</summary>
    public static List<RendererInfo.ProgramInfo> Infos()
    {
        var list = new List<RendererInfo.ProgramInfo>(_cache.Count);
        foreach (var set in _cache.Values)
        {
            if (!_infos.TryGetValue(set, out var info))
                _infos[set] = info = new RendererInfo.ProgramInfo { id = _infos.Count, name = set.Name, type = set.Params.ShaderID ?? "ShaderMaterial", cacheKey = set.Key };
            list.Add(info);
        }
        return list;
    }

    private int _outputMask = -1;
    /// <summary>[mrt] The colour locations the fragment stage writes (<see cref="ProgramBuilder.ActiveOutputMask"/>).</summary>
    public int ActiveOutputMask => _outputMask >= 0 ? _outputMask : _outputMask = ProgramBuilder.ActiveOutputMask(Params, FragmentSource);

    public ThreeStaticProgram Static => _static ??= Compile<ThreeStaticProgram>(0, (n, vs, fs) => new ThreeStaticProgram(this, n, vs, fs))!;
    public ThreeInstancedProgram? Instanced
    {
        get
        {
            if (_instanced != null || _instFailed)
                return _instanced;
            try
            {
                _instanced = Compile<ThreeInstancedProgram>(1, (n, vs, fs) => new ThreeInstancedProgram(this, n, vs, fs));
            }
            catch (Exception e) when (e.Message.Contains("MAX_VERTEX_ATTRIBS", StringComparison.Ordinal))
            {
                // OpenGL on macOS counts gl_InstanceID / gl_VertexID as vertex attributes: a program with all 16 slots in use
                // (e.g. 7 custom attributes beside instanceMatrix, instanceColor and vertex colours) that reads them does
                // not link. Without instanceColor (13) it fits — instance colours are then ignored (WebGPU has no such limit).
                try
                {
                    _instanced = Compile<ThreeInstancedProgram>(1, (n, vs, fs) => new ThreeInstancedProgram(this, n, vs, fs), noInstanceColor: true);
                    System.Console.WriteLine($"[three] {Name}: instanced variant without instanceColor (the GL vertex-attribute limit)");
                }
                catch (Exception e2) { _instFailed = true; System.Console.WriteLine($"[three] {Name}: no instanced variant ({FirstLine(e2.Message)})"); }
            }
            catch (Exception e) { _instFailed = true; System.Console.WriteLine($"[three] {Name}: no instanced variant ({FirstLine(e.Message)})"); }
            return _instanced;
        }
    }
    public ThreeSkinnedProgram? Skinned
    {
        get
        {
            if (_skinned != null || _skinFailed)
                return _skinned;
            try
            {
                _skinned = Compile<ThreeSkinnedProgram>(2, (n, vs, fs) => new ThreeSkinnedProgram(this, n, vs, fs));
            }
            catch (Exception e) { _skinFailed = true; System.Console.WriteLine($"[three] {Name}: no skinned variant ({FirstLine(e.Message)})"); }
            return _skinned;
        }
    }

    /// <summary>[batching] The automatic-batch variant for objects (lane 3), or null when the program can't batch.</summary>
    public ThreeBatchedProgram? BatchedObjects
    {
        get
        {
            if (_batchedObjects != null || _batchedObjectsFailed)
                return _batchedObjects;
            try
            {
                _batchedObjects = Compile<ThreeBatchedProgram>(3, (n, vs, fs) => new ThreeBatchedProgram(this, n, vs, fs, instances: false));
            }
            catch (Exception e) { _batchedObjectsFailed = true; BatchNote(e); }
            return _batchedObjects;
        }
    }
    /// <summary>[batching] The automatic-batch variant for InstancedMesh instances (lane 4), or null.</summary>
    public ThreeBatchedProgram? BatchedInstances
    {
        get
        {
            if (_batchedInstances != null || _batchedInstancesFailed)
                return _batchedInstances;
            try
            {
                _batchedInstances = Compile<ThreeBatchedProgram>(Params.Batching ? 5 : 4, (n, vs, fs) => new ThreeBatchedProgram(this, n, vs, fs, instances: true));
            }
            catch (Exception e) { _batchedInstancesFailed = true; BatchNote(e); }
            return _batchedInstances;
        }
    }
    private void BatchNote(Exception e)
    {
        // not batchable is normal (ShaderMaterials reading gl_VertexID, BatchedMesh, …); a compile error is not
        if (e is not NotSupportedException || Environment.GetEnvironmentVariable("BDV_THREE_DEBUG") == "1")
            System.Console.WriteLine($"[three] {Name}: no batched variant ({FirstLine(e.Message)})");
    }

    private T? Compile<T>(int lane, Func<string, string, string, T> make, bool noInstanceColor = false) where T : Shader
    {
        // user-GLSL static programs never draw automatic instance batches: their custom attributes may use slots 5–11 too
        var (vs, fs, layout) = ProgramBuilder.Build(Params, VertexSource, FragmentSource, lane, Name, wideStatic: UserGlsl && lane == 0, noInstanceColor: noInstanceColor);
        string n = $"three_{Name}_{(lane == 0 ? "static" : lane == 1 ? "instanced" : lane == 2 ? "skinned" : lane == 3 ? "batched" : lane == 4 ? "batchedinst" : "batchedbatch")}";
        if (ProgramLog)
            System.Console.WriteLine($"[program] compile {n} at {BdvEngine.Time.Total:0.00}s (programs: {Count})");
        var dump = Environment.GetEnvironmentVariable("BDV_THREE_DUMP");   // debugging: write the generated GLSL
        if (!string.IsNullOrEmpty(dump))
        {
            Directory.CreateDirectory(dump);
            File.WriteAllText(System.IO.Path.Combine(dump, n + ".vert"), vs);
            File.WriteAllText(System.IO.Path.Combine(dump, n + ".frag"), fs);
        }
        try
        {
            var sh = make(n, vs, fs);
            sh.AttributeLayout = layout;
            return sh;
        }
        catch (Exception e) { throw HookShaderCommon.Annotate(e, n, vs, fs); }
    }

    private static readonly bool ProgramLog = Environment.GetEnvironmentVariable("BDV_PROGRAM_LOG") == "1";
    private static string FirstLine(string s)
    {
        int i = s.IndexOf('\n');
        return i < 0 ? s : s[..i];
    }

    public void Dispose()
    {
        _static?.Dispose();
        _instanced?.Dispose();
        _skinned?.Dispose();
        _batchedObjects?.Dispose();
        _batchedInstances?.Dispose();
        _cache.Remove(Key);
        _infos.Remove(this);
    }
}

/// <summary>Uniform plumbing shared by the three program variants (locations are per program, so one per variant). Uniforms
/// are enumerated and uploaded through the <see cref="Shader"/> APIs ([webgpu] wave 2: one code path for both backends — GL's
/// active uniforms and glUniform*v calls on GL, the translated program's uniform blocks on WebGPU).</summary>
internal sealed class ProgramBinder
{
    private readonly Shader _s;
    /// <summary>[webgpu] True on the RHI backend: the Shader setters don't count uploads there (they do on GL).</summary>
    private readonly bool _rhi = Gfx.IsRhi;
    private readonly Dictionary<string, int> _units = new();
    private readonly Dictionary<string, UInfo> _active = new();
    /// <summary>One active uniform and the value last uploaded to it ([perf] same-value uploads are skipped: on this driver
    /// every glUniform call — even of the same value — costs at the next draw).</summary>
    private sealed class UInfo
    {
        public readonly Shader.Location loc; public readonly GLEnum type; public readonly int size;
        public float[]? c; public int cn = -1, ck;
        public UInfo[]? elems;   // an array's elements 1.. (their caches go stale when the whole array is uploaded)
        public UInfo? parent;    // an element's array (its cache goes stale when one element is uploaded)
        public UInfo(Shader.Location l, GLEnum t, int s)
        {
            loc = l;
            type = t;
            size = s;
        }
    }
    /// <summary>True (nothing to do) when <paramref name="u"/> already holds these <paramref name="n"/> floats (bitwise) of
    /// upload kind <paramref name="kind"/>; else records them.</summary>
    private static unsafe bool Same(UInfo u, float* p, int n, int kind)
    {
        if (u.elems != null)
        foreach (var el in u.elems)
        if (el != null)
            el.cn = -1;   // the upload may cover the elements
        if (u.parent != null)
            u.parent.cn = -1;
        var c = u.c;
        if (c != null && u.cn == n && u.ck == kind)
        {
            int i = 0;
            for (; i < n; i++)
            if (BitConverter.SingleToInt32Bits(c[i]) != BitConverter.SingleToInt32Bits(p[i]))
                break;
            if (i == n)
                return true;
        }
        if (c == null || c.Length < n)
            u.c = c = new float[Math.Max(n, 4)];
        for (int i = 0; i < n; i++)
            c[i] = p[i];
        u.cn = n;
        u.ck = kind;
        return false;
    }
    // uploads (glUniform{1-4}fv / iv, glUniformMatrix{3,4}fv on GL — counted there by the Shader; counted here on WebGPU)
    private unsafe void Floats(UInfo u, float* v, int comps, int count)
    {
        if (_rhi)
            RenderStats.Uniform();
        _s.SetUniformFloats(u.loc, v, comps, count);
    }
    private unsafe void Matrices(UInfo u, float* v, int columns, int count)
    {
        if (_rhi)
            RenderStats.Uniform();
        _s.SetUniformMatrices(u.loc, v, columns, count);
    }
    private unsafe void UF1(UInfo u, float x)
    {
        float* v = stackalloc float[1] { x };
        if (!Same(u, v, 1, 1))
            Floats(u, v, 1, 1);
    }
    private unsafe void UI1(UInfo u, int x)
    {
        float* v = stackalloc float[1] { BitConverter.Int32BitsToSingle(x) };
        if (Same(u, v, 1, 101))
            return;
        if (_rhi)
            RenderStats.Uniform();
        _s.SetUniformInts(u.loc, &x, 1, 1);
    }
    private unsafe void UF2(UInfo u, float x, float y)
    {
        float* v = stackalloc float[2] { x, y };
        if (!Same(u, v, 2, 2))
            Floats(u, v, 2, 1);
    }
    private unsafe void UF3(UInfo u, float x, float y, float z)
    {
        float* v = stackalloc float[3] { x, y, z };
        if (!Same(u, v, 3, 3))
            Floats(u, v, 3, 1);
    }
    private unsafe void UF4(UInfo u, float x, float y, float z, float w)
    {
        float* v = stackalloc float[4] { x, y, z, w };
        if (!Same(u, v, 4, 4))
            Floats(u, v, 4, 1);
    }
    private unsafe void UM3(UInfo u, float* f, uint count = 1)
    {
        if (!Same(u, f, 9 * (int)count, 9))
            Matrices(u, f, 3, (int)count);
    }
    private unsafe void UM4(UInfo u, float* f, uint count = 1)
    {
        if (!Same(u, f, 16 * (int)count, 16))
            Matrices(u, f, 4, (int)count);
    }
    private unsafe void UV(UInfo u, float* f, int comps, uint count)
    {
        if (Same(u, f, comps * (int)count, 200 + comps))
            return;
        Floats(u, f, Math.Clamp(comps, 1, 4), (int)count);
    }
    private static readonly int[] UnitOrder = { 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 0, 1 };   // 15: the batch item buffer
    public readonly Lane LaneKind;
    public enum Lane
    {
        Static, Instanced, Skinned
    }
    /// <summary>Program compiled for a back-face pass (BackSide, or the back pass of a transparent DoubleSide material).</summary>
    public bool FlipSided;

    public ProgramBinder(Shader s, Lane lane)
    {
        _s = s;
        LaneKind = lane;
        // enumerate active uniforms once (types for ShaderMaterial uniforms; the program is current right after Load+Use)
        s.Use();
        foreach (var au in s.ActiveUniforms())
        {
            string name = au.Name;
            var info = new UInfo(s.UniformIfPresent(name), au.Type, au.Size);   // one value cache per location: every name of it shares it
            if (name.EndsWith("[0]"))
            {
                name = name[..^3];
                info.elems = new UInfo[au.Size];
                for (int k = 1; k < au.Size; k++)   // element locations are not guaranteed consecutive: look each up
                    _active[name + "[" + k + "]"] = info.elems[k] = new UInfo(s.UniformIfPresent(name + "[" + k + "]"), au.Type, 1) { parent = info };
                _active[name + "[0]"] = info;
            }
            _active[name] = info;
        }
        _active.TryGetValue(ProgramBuilder.DfgTextureName, out _dfgLut);
    }

    public bool Has(string name) => _active.ContainsKey(name);

    // ── scalar / vector / matrix helpers (lenient: missing uniforms are no-ops) ──
    public void F(string n, double v)
    {
        if (_active.TryGetValue(n, out var u))
        {
            if (u.type is GLEnum.Int or GLEnum.Bool)
                UI1(u, (int)v);
            else
                UF1(u, (float)v);
        }
    }
    public void I(string n, int v)
    {
        if (_active.TryGetValue(n, out var u))
        {
            if (u.type == GLEnum.Float)
                UF1(u, (float)v);
            else
                UI1(u, v);
        }
    }
    public void B(string n, bool v) => I(n, v ? 1 : 0);
    public void V2(string n, double x, double y)
    {
        if (_active.TryGetValue(n, out var u))
            UF2(u, (float)x, (float)y);
    }
    public void V3(string n, double x, double y, double z)
    {
        if (_active.TryGetValue(n, out var u))
            UF3(u, (float)x, (float)y, (float)z);
    }
    public void V3(string n, in NVector3 v)
    {
        if (_active.TryGetValue(n, out var u))
            UF3(u, v.X, v.Y, v.Z);
    }
    public void V4(string n, double x, double y, double z, double w)
    {
        if (_active.TryGetValue(n, out var u))
            UF4(u, (float)x, (float)y, (float)z, (float)w);
    }
    public void C(string n, Color c)
    {
        if (_active.TryGetValue(n, out var u))
        {
            if (u.type == GLEnum.FloatVec4)
                UF4(u, (float)c.r, (float)c.g, (float)c.b, 1f);
            else
                UF3(u, (float)c.r, (float)c.g, (float)c.b);
        }
    }
    public void CScaled(string n, Color c, double k)
    {
        if (_active.TryGetValue(n, out var u))
            UF3(u, (float)(c.r * k), (float)(c.g * k), (float)(c.b * k));
    }
    public unsafe void M4(string n, in Matrix4x4 m)
    {
        if (_active.TryGetValue(n, out var u))
        {
            var c = m;
            UM4(u, (float*)&c);
        }
    }
    public unsafe void M4(string n, Matrix4 m)
    {
        if (_active.TryGetValue(n, out var u))
        {
            var c = m.ToNumerics();
            UM4(u, (float*)&c);
        }
    }
    /// <summary>Upper 3x3 of a System.Numerics (row-vector) matrix as a GLSL mat3.</summary>
    public unsafe void M3Of(string n, in Matrix4x4 m)
    {
        if (!_active.TryGetValue(n, out var u))
            return;
        float* f = stackalloc float[9] { m.M11, m.M12, m.M13, m.M21, m.M22, m.M23, m.M31, m.M32, m.M33 };
        UM3(u, f);
    }
    public unsafe void M3(string n, Matrix3 m)
    {
        if (!_active.TryGetValue(n, out var u))
            return;
        var e = m.elements;
        float* f = stackalloc float[9] { (float)e[0], (float)e[1], (float)e[2], (float)e[3], (float)e[4], (float)e[5], (float)e[6], (float)e[7], (float)e[8] };
        UM3(u, f);
    }

    /// <summary>Bind a texture to the unit reserved for sampler <paramref name="n"/> (white when null).</summary>
    public void T(string n, Texture? t)
    {
        if (!_active.TryGetValue(n, out var u))
            return;
        if (!_units.TryGetValue(n, out int unit))
        {
            unit = UnitOrder[Math.Min(_units.Count, UnitOrder.Length - 1)];
            _units[n] = unit;
            UI1(u, unit);
        }
        var et = t != null ? TextureBridge.Get(t) : null;
        (et ?? Materials3D.White).Activate(unit);
        Gfx.Ctx.ActiveTexture(TextureUnit.Texture0);
    }
    /// <summary>A ShaderMaterial sampler uniform whose value is null: three binds its empty texture there (WebGLUniforms
    /// setValueT1 / T3D1 / T2DArray1: <c>v || emptyTexture</c> → WebGLState's 1×1 texture of zeros), so the shader reads
    /// (0, 0, 0, 0) — not whatever an earlier draw left on the unit (a 3D texture there made a sampler2D read the RHI's
    /// white fallback). Cube and shadow samplers, and the lights' LTC tables (set by the renderer), keep their binding.</summary>
    private void NullSampler(string name)
    {
        if (!_active.TryGetValue(name, out var u) || name is "ltc_1" or "ltc_2")
            return;
        ETexture? z = u.type switch
        {
            GLEnum.Sampler2D => Zero2D,
            GLEnum.Sampler3D => Zero3D,
            GLEnum.Sampler2DArray => Zero2DArray,
            _ => null,
        };
        if (z != null)
            TE(name, u, z);
    }
    private static ETexture? _zero2D, _zero3D, _zero2DArray;
    private static ETexture Zero2D => _zero2D ??= ETexture.CreateData("three_empty_2d", 1, 1, new byte[4], TextureFormat.RGBA, TextureOptions.DataTexture, register: false);
    private static unsafe ETexture Zero3D
    {
        get
        {
            if (_zero3D != null)
                return _zero3D;
            byte* px = stackalloc byte[4];
            *(uint*)px = 0;
            return _zero3D = ETexture.Create3D("three_empty_3d", 1, 1, 1, TextureFormat.RGBA, TexelType.UnsignedByte, px, TextureOptions.DataTexture, register: false);
        }
    }
    private static ETexture Zero2DArray => _zero2DArray ??= ETexture.CreateArray("three_empty_2darray", 1, 1, 1, TextureOptions.DataTexture, register: false);

    public void TUnit(string n, int unit)
    {
        if (_active.TryGetValue(n, out var u))
            UI1(u, unit);
    }

    /// <summary>Bind an engine texture to the unit reserved for sampler <paramref name="u"/> (named <paramref name="n"/>).</summary>
    private void TE(string n, UInfo u, ETexture tex)
    {
        if (!_units.TryGetValue(n, out int unit))
        {
            unit = UnitOrder[Math.Min(_units.Count, UnitOrder.Length - 1)];
            _units[n] = unit;
            UI1(u, unit);
        }
        tex.Activate(unit);
        Gfx.Ctx.ActiveTexture(TextureUnit.Texture0);
    }
    /// <summary>[webgpu] The DFG LUT texture of the physical lighting chunks on the RHI backend (ProgramBuilder.DfgGlsl).</summary>
    private UInfo? _dfgLut;
    private static ETexture? _dfgTex;
    private static ETexture DfgTexture => _dfgTex ??= ETexture.CreateData("three_dfg_lut", 16, 16, ProgramBuilder.DfgTexels(), TextureFormat.RGBA, halfFloat: true,
        TextureOptions.DataTexture, register: false);

    /// <summary>Map texture + its uv transform (three's <c>refreshTransformUniform</c>).</summary>
    public void Map(string n, Texture? t)
    {
        T(n, t);
        if (t == null)
            return;
        if (t.matrixAutoUpdate)
            t.updateMatrix();
        M3(n + "Transform", t.matrix);
    }

    /// <summary>A ShaderMaterial / onBeforeCompile uniform, uploaded by its value type and the GLSL type.</summary>
    public unsafe void Custom(string name, object? value)
    {
        if (value == null)
        {
            NullSampler(name);
            return;
        }
        if (!_active.TryGetValue(name, out var u))
        {
            // structs / arrays of structs: try member-wise for plain objects is out of scope; arrays handled below
            return;
        }
        switch (value)
        {
            case double d:
                F(name, d);
                break;
            case float f:
                F(name, f);
                break;
            case int i:
                I(name, i);
                break;
            case long l:
                I(name, (int)l);
                break;
            case bool b:
                B(name, b);
                break;
            case Vector2 v2:
                V2(name, v2.x, v2.y);
                break;
            case Vector3 v3:
                V3(name, v3.x, v3.y, v3.z);
                break;
            case Vector4 v4:
                UF4(u, (float)v4.x, (float)v4.y, (float)v4.z, (float)v4.w);
                break;
            case Quaternion q:
                UF4(u, (float)q.x, (float)q.y, (float)q.z, (float)q.w);
                break;
            case Color c:
                C(name, c);
                break;
            case Matrix3 m3:
                M3(name, m3);
                break;
            case Matrix4 m4:
                M4(name, m4);
                break;
            case Texture t:
                T(name, t);
                break;
            // arrays convert into a reused scratch buffer: binding them every draw allocates nothing
            case double[] da:
                {
                    var f = Scratch(da.Length);
                    for (int i = 0; i < da.Length; i++)
                        f[i] = (float)da[i];
                    FloatArray(u, f, da.Length);
                    break;
                }
            case float[] fa:
                FloatArray(u, fa, fa.Length);
                break;
            case List<double> dl:
                {
                    var f = Scratch(dl.Count);
                    for (int i = 0; i < dl.Count; i++)
                        f[i] = (float)dl[i];
                    FloatArray(u, f, dl.Count);
                    break;
                }
            case Float32Array { IsStorageView: false } f32:
                FloatArray(u, f32.array, f32.array.Length);
                break;
            case Float32Array fv:
                {
                    var f = Scratch(fv.length);
                    for (int i = 0; i < fv.length; i++)
                        f[i] = (float)fv[i];
                    FloatArray(u, f, fv.length);
                    break;
                }   // a view over another array's storage
            case Vector2[] a2:
                {
                    var f = Scratch(a2.Length * 2);
                    for (int i = 0; i < a2.Length; i++)
                    {
                        f[i * 2] = (float)a2[i].x;
                        f[i * 2 + 1] = (float)a2[i].y;
                    }
                    fixed (float* p = f)
                        UV(u, p, 2, (uint)Math.Min(a2.Length, u.size));
                    break;
                }
            case Vector3[] a3:
                {
                    var f = Scratch(a3.Length * 3);
                    for (int i = 0; i < a3.Length; i++)
                    {
                        f[i * 3] = (float)a3[i].x;
                        f[i * 3 + 1] = (float)a3[i].y;
                        f[i * 3 + 2] = (float)a3[i].z;
                    }
                    fixed (float* p = f)
                        UV(u, p, 3, (uint)Math.Min(a3.Length, u.size));
                    break;
                }
            case Color[] ac:
                {
                    var f = Scratch(ac.Length * 3);
                    for (int i = 0; i < ac.Length; i++)
                    {
                        f[i * 3] = (float)ac[i].r;
                        f[i * 3 + 1] = (float)ac[i].g;
                        f[i * 3 + 2] = (float)ac[i].b;
                    }
                    fixed (float* p = f)
                        UV(u, p, 3, (uint)Math.Min(ac.Length, u.size));
                    break;
                }
            case Vector4[] a4:
                {
                    var f = Scratch(a4.Length * 4);
                    for (int i = 0; i < a4.Length; i++)
                    {
                        f[i * 4] = (float)a4[i].x;
                        f[i * 4 + 1] = (float)a4[i].y;
                        f[i * 4 + 2] = (float)a4[i].z;
                        f[i * 4 + 3] = (float)a4[i].w;
                    }
                    fixed (float* p = f)
                        UV(u, p, 4, (uint)Math.Min(a4.Length, u.size));
                    break;
                }
            case Matrix4[] am:
                {
                    var f = Scratch(am.Length * 16);
                    for (int i = 0; i < am.Length; i++)
                    for (int k = 0; k < 16; k++)
                        f[i * 16 + k] = (float)am[i].elements[k];
                    fixed (float* p = f)
                        UM4(u, p, (uint)Math.Min(am.Length, u.size));
                    break;
                }
            case Texture[] at:
                for (int i = 0; i < at.Length; i++)
                    T(name + "[" + i + "]", at[i]);
                break;
            // JS arrays (compiled TS: BdvEngine.Js.JsArray<T>, any IList<T>)
            case IList<double> ld:
                {
                    var f = Scratch(ld.Count);
                    for (int i = 0; i < ld.Count; i++)
                        f[i] = (float)ld[i];
                    FloatArray(u, f, ld.Count);
                    break;
                }
            case IList<Vector2> l2:
                {
                    var f = Scratch(l2.Count * 2);
                    for (int i = 0; i < l2.Count; i++)
                    {
                        f[i * 2] = (float)l2[i].x;
                        f[i * 2 + 1] = (float)l2[i].y;
                    }
                    FloatArray(u, f, l2.Count * 2);
                    break;
                }
            case IList<Vector3> l3:
                {
                    var f = Scratch(l3.Count * 3);
                    for (int i = 0; i < l3.Count; i++)
                    {
                        f[i * 3] = (float)l3[i].x;
                        f[i * 3 + 1] = (float)l3[i].y;
                        f[i * 3 + 2] = (float)l3[i].z;
                    }
                    FloatArray(u, f, l3.Count * 3);
                    break;
                }
            case IList<Vector4> l4:
                {
                    var f = Scratch(l4.Count * 4);
                    for (int i = 0; i < l4.Count; i++)
                    {
                        f[i * 4] = (float)l4[i].x;
                        f[i * 4 + 1] = (float)l4[i].y;
                        f[i * 4 + 2] = (float)l4[i].z;
                        f[i * 4 + 3] = (float)l4[i].w;
                    }
                    FloatArray(u, f, l4.Count * 4);
                    break;
                }
            case IList<Color> lc:
                {
                    var f = Scratch(lc.Count * 3);
                    for (int i = 0; i < lc.Count; i++)
                    {
                        f[i * 3] = (float)lc[i].r;
                        f[i * 3 + 1] = (float)lc[i].g;
                        f[i * 3 + 2] = (float)lc[i].b;
                    }
                    FloatArray(u, f, lc.Count * 3);
                    break;
                }
            case IList<Matrix4> lm:
                {
                    var f = Scratch(lm.Count * 16);
                    for (int i = 0; i < lm.Count; i++)
                    for (int k = 0; k < 16; k++)
                        f[i * 16 + k] = (float)lm[i].elements[k];
                    FloatArray(u, f, lm.Count * 16);
                    break;
                }
            case IList<Texture> lt:
                for (int i = 0; i < lt.Count; i++)
                    T(name + "[" + i + "]", lt[i]);
                break;
            case System.Collections.IList lo when lo.Count > 0 && lo[0] is double:
                {
                    var f = Scratch(lo.Count);
                    for (int i = 0; i < lo.Count; i++)
                        f[i] = lo[i] is double dd ? (float)dd : 0f;
                    FloatArray(u, f, lo.Count);
                    break;
                }
            // a plain JS object { x, y, z, w } (compiled TS literal / JsObject) as a vec2 / vec3 / vec4: three's WebGLUniforms
            // setters read .x .y .z .w of whatever object the uniform holds
            case BdvEngine.Js.IJsObject jo when u.type is GLEnum.FloatVec2 or GLEnum.FloatVec3 or GLEnum.FloatVec4:
                {
                    PlainXyzw(jo, out double x, out double y, out double z, out double w);
                    if (u.type == GLEnum.FloatVec2)
                        UF2(u, (float)x, (float)y);
                    else if (u.type == GLEnum.FloatVec3)
                        UF3(u, (float)x, (float)y, (float)z);
                    else
                        UF4(u, (float)x, (float)y, (float)z, (float)w);
                    break;
                }
        }
    }

    /// <summary>Per object type: compiled readers of its public double fields x, y, z, w (a tsnet object-literal class), null
    /// when it has none (read through the JS object protocol instead).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Func<object, double>?[]?> _xyzw = new();
    private static void PlainXyzw(BdvEngine.Js.IJsObject o, out double x, out double y, out double z, out double w)
    {
        var acc = _xyzw.GetOrAdd(o.GetType(), static t =>
        {
            var r = new Func<object, double>?[4];
            bool any = false;
            string[] names = { "x", "y", "z", "w" };
            for (int i = 0; i < 4; i++)
            {
                var f = t.GetField(names[i], System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (f == null || f.FieldType != typeof(double))
                    continue;
                var p = System.Linq.Expressions.Expression.Parameter(typeof(object));
                r[i] = System.Linq.Expressions.Expression.Lambda<Func<object, double>>(
                    System.Linq.Expressions.Expression.Field(System.Linq.Expressions.Expression.Convert(p, t), f), p).Compile();
                any = true;
            }
            return any ? r : null;
        });
        if (acc != null)
        {
            x = acc[0]?.Invoke(o) ?? 0;
            y = acc[1]?.Invoke(o) ?? 0;
            z = acc[2]?.Invoke(o) ?? 0;
            w = acc[3]?.Invoke(o) ?? 0;
            return;
        }
        static double N(BdvEngine.Js.IJsObject j, string k) => j.__tryGet(k, out var v) ? TypedArray.ToNumber(v) : 0;
        x = N(o, "x");
        y = N(o, "y");
        z = N(o, "z");
        w = N(o, "w");
    }
    private static float[] _scratch = new float[64];
    private static float[] Scratch(int n)
    {
        if (_scratch.Length < n)
            _scratch = new float[Math.Max(n, _scratch.Length * 2)];
        return _scratch;
    }

    /// <summary>Upload the first <paramref name="len"/> floats of <paramref name="f"/> as the uniform's GLSL type.</summary>
    private unsafe void FloatArray(UInfo u, float[] f, int len)
    {
        uint n;
        fixed (float* p = f)
            switch (u.type)
            {
                case GLEnum.FloatVec2:
                    n = (uint)Math.Min(len / 2, u.size);
                    UV(u, p, 2, n);
                    break;
                case GLEnum.FloatVec3:
                    n = (uint)Math.Min(len / 3, u.size);
                    UV(u, p, 3, n);
                    break;
                case GLEnum.FloatVec4:
                    n = (uint)Math.Min(len / 4, u.size);
                    UV(u, p, 4, n);
                    break;
                case GLEnum.FloatMat3:
                    n = (uint)Math.Min(len / 9, u.size);
                    UM3(u, p, n);
                    break;
                case GLEnum.FloatMat4:
                    n = (uint)Math.Min(len / 16, u.size);
                    UM4(u, p, n);
                    break;
                default:
                    n = (uint)Math.Min(len, u.size);
                    UV(u, p, 1, n);
                    break;
            }
    }

    // ── frame uniforms ──

    private static bool _pointSizeOn;
    public void BindFrame(in FrameParams f)
    {
        var tf = ThreeFrame.Current;
        // WebGL always honours gl_PointSize; core GL needs PROGRAM_POINT_SIZE (the engine itself draws no GL_POINTS)
        if (!_pointSizeOn)
        {
            Gfx.Ctx.Enable(EnableCap.ProgramPointSize);
            _pointSizeOn = true;
        }
        M4("projectionMatrix", f.Proj);
        M4("viewMatrix", f.View);
        V3("cameraPosition", f.ViewPos);
        bool ortho = MathF.Abs(f.Proj.M44 - 1f) < 1e-4f && MathF.Abs(f.Proj.M34) < 1e-4f;
        B("isOrthographic", ortho);
        F("toneMappingExposure", tf.ToneMappingExposure);
        if (LaneKind == Lane.Instanced)
        {
            M4("modelMatrix", Matrix4x4.Identity);
            M4("modelViewMatrix", f.View);
            M3Of("normalMatrix", f.View);
        }

        // lights (world → view space with this pass's view matrix)
        var view = f.View;
        V3("ambientLightColor", tf.Ambient);
        for (int i = 0; i < tf.Dir.Count; i++)
        {
            var (dir, col) = tf.Dir[i];
            var d = NVector3.Normalize(NVector3.TransformNormal(dir, view));
            V3(DirNames[Math.Min(i, 15)].dir, d);
            V3(DirNames[Math.Min(i, 15)].color, col);
        }
        for (int i = 0; i < tf.Point.Count; i++)
        {
            var (pos, col, dist, decay) = tf.Point[i];
            var p = NVector3.Transform(pos, view);
            var nm = PointNames[Math.Min(i, 31)];
            V3(nm.pos, p);
            V3(nm.color, col);
            F(nm.distance, dist);
            F(nm.decay, decay);
        }
        for (int i = 0; i < tf.Spot.Count; i++)
        {
            var (pos, dir, col, dist, decay, cone, pen) = tf.Spot[i];
            var p = NVector3.Transform(pos, view);
            var d = NVector3.Normalize(NVector3.TransformNormal(dir, view));
            var nm = SpotNames[Math.Min(i, 31)];
            V3(nm.pos, p);
            V3(nm.dir, d);
            V3(nm.color, col);
            F(nm.distance, dist);
            F(nm.decay, decay);
            F(nm.cone, cone);
            F(nm.pen, pen);
        }
        for (int i = 0; i < tf.Hemi.Count; i++)
        {
            var (dir, sky, ground) = tf.Hemi[i];
            var d = NVector3.Normalize(NVector3.TransformNormal(dir, view));
            var nm = HemiNames[Math.Min(i, 7)];
            V3(nm.dir, d);
            V3(nm.sky, sky);
            V3(nm.ground, ground);
        }
        if (f.ShadowsOn && tf.NumDirShadows > 0)
        {
            // three's shadow matrix = bias · lightProj · lightView; the engine's light view-projection maps depth the same
            // way it writes the shadow map (both get *0.5+0.5), so the comparison is consistent.
            var sm = f.LightViewProj * Matrix4x4.CreateScale(0.5f) * Matrix4x4.CreateTranslation(0.5f, 0.5f, 0.5f);
            M4("directionalShadowMatrix", sm);
            TUnit("directionalShadowMap", ShadowMap.ShadowTextureUnit);
            F("directionalLightShadows[0].shadowIntensity", tf.ShadowIntensity);
            F("directionalLightShadows[0].shadowBias", tf.ShadowBias);
            F("directionalLightShadows[0].shadowNormalBias", tf.ShadowNormalBias);
            F("directionalLightShadows[0].shadowRadius", tf.ShadowRadius);
            float res = f.ShadowTexel > 0 ? 1f / f.ShadowTexel : 2048f;
            V2("directionalLightShadows[0].shadowMapSize", res, res);
        }
        for (int i = 0; i < tf.Sun.Count && i < SunNames.Length; i++)
        {
            var (dir, col) = tf.Sun[i];
            V3(SunNames[i].dir, NVector3.Normalize(NVector3.TransformNormal(dir, view)));
            V3(SunNames[i].color, col);
        }
        if (tf.ShadowMapEnabled)
        {
            // three's sunLightShadows / sunShadowMap / sunShadowMatrix / sunShadowCascade (live: the matrices of the last
            // shadow update, e.g. a viewmodel pass that does not re-render the maps)
            for (int i = 0; i < tf.SunShadows.Count && i < SunShadowNames.Length; i++)
            {
                var sh = tf.SunShadows[i];
                var nm = SunShadowNames[i];
                F(nm.intensity, sh.Intensity);
                F(nm.bias, sh.Bias);
                F(nm.normalBias, sh.NormalBias);
                F(nm.radius, sh.Radius);
                V2(nm.size, sh.MapW, sh.MapH);
                T(nm.map, sh.Map);
                for (int j = 0; j < 2; j++)
                {
                    int k = i * 2 + j;
                    if (k >= CascadeNames.Length)
                        break;
                    M4(CascadeNames[k].matrix, sh.Shadow.getMatrix(j));
                    var cd = sh.Shadow._cascadeData[j];
                    V4(CascadeNames[k].cascade, cd.x, cd.y, cd.z, cd.w);
                }
            }
            for (int i = 0; i < tf.PointShadows.Count && i < PointShadowNames.Length; i++)
            {
                var sh = tf.PointShadows[i];
                var nm = PointShadowNames[i];
                F(nm.intensity, sh.Intensity);
                F(nm.bias, sh.Bias);
                F(nm.normalBias, sh.NormalBias);
                F(nm.radius, sh.Radius);
                V2(nm.size, sh.MapW, sh.MapH);
                F(nm.near, sh.Near);
                F(nm.far, sh.Far);
                T(nm.map, sh.Map);
                M4(nm.matrix, sh.Matrix);
            }
        }
        // fog
        if (tf.Fog != null)
        {
            V3("fogColor", tf.FogColorUniform);
            if (tf.Fog is Fog lf)
            {
                F("fogNear", lf.near);
                F("fogFar", lf.far);
            }
            else if (tf.Fog is FogExp2 ef)
                F("fogDensity", ef.density);
        }
        // global clipping planes (view space)
        int ci = 0;
        foreach (var pl in tf.ClippingPlanes)
            SetClipPlane(ci++, pl, view);
        _clipBase = ci;
    }
    private int _clipBase;
    private void SetClipPlane(int i, Plane pl, in Matrix4x4 view)
    {
        // plane in view space: transform normal by the view rotation, constant from a point on the plane
        var n = NVector3.Normalize(NVector3.TransformNormal(pl.normal.ToNumerics(), view));
        var p0 = NVector3.Transform((pl.normal.ToNumerics() * (float)-pl.constant), view);
        if (_active.TryGetValue(ClipNames[Math.Min(i, 15)], out var u))
            UF4(u, n.X, n.Y, n.Z, -NVector3.Dot(n, p0));
    }

    private static readonly (string dir, string color)[] SunNames = Enumerable.Range(0, 8).Select(i => ($"sunLights[{i}].direction", $"sunLights[{i}].color")).ToArray();
    private static readonly (string intensity, string bias, string normalBias, string radius, string size, string map)[] SunShadowNames = Enumerable.Range(0, 4)
        .Select(i => ($"sunLightShadows[{i}].shadowIntensity", $"sunLightShadows[{i}].shadowBias", $"sunLightShadows[{i}].shadowNormalBias", $"sunLightShadows[{i}].shadowRadius",
                      $"sunLightShadows[{i}].shadowMapSize", $"sunShadowMap[{i}]")).ToArray();
    private static readonly (string matrix, string cascade)[] CascadeNames = Enumerable.Range(0, 8).Select(i => ($"sunShadowMatrix[{i}]", $"sunShadowCascade[{i}]")).ToArray();
    private static readonly (string intensity, string bias, string normalBias, string radius, string size, string near, string far, string map, string matrix)[] PointShadowNames = Enumerable.Range(0, 8)
        .Select(i => ($"pointLightShadows[{i}].shadowIntensity", $"pointLightShadows[{i}].shadowBias", $"pointLightShadows[{i}].shadowNormalBias", $"pointLightShadows[{i}].shadowRadius",
                      $"pointLightShadows[{i}].shadowMapSize", $"pointLightShadows[{i}].shadowCameraNear", $"pointLightShadows[{i}].shadowCameraFar", $"pointShadowMap[{i}]", $"pointShadowMatrix[{i}]")).ToArray();
    private static readonly string[] ClipNames = Enumerable.Range(0, 16).Select(i => $"clippingPlanes[{i}]").ToArray();
    private static readonly (string dir, string color)[] DirNames = Enumerable.Range(0, 16).Select(i => ($"directionalLights[{i}].direction", $"directionalLights[{i}].color")).ToArray();
    private static readonly (string pos, string color, string distance, string decay)[] PointNames = Enumerable.Range(0, 32).Select(i => ($"pointLights[{i}].position", $"pointLights[{i}].color", $"pointLights[{i}].distance", $"pointLights[{i}].decay")).ToArray();
    private static readonly (string pos, string dir, string color, string distance, string decay, string cone, string pen)[] SpotNames = Enumerable.Range(0, 32)
        .Select(i => ($"spotLights[{i}].position", $"spotLights[{i}].direction", $"spotLights[{i}].color", $"spotLights[{i}].distance", $"spotLights[{i}].decay", $"spotLights[{i}].coneCos", $"spotLights[{i}].penumbraCos")).ToArray();
    private static readonly (string dir, string sky, string ground)[] HemiNames = Enumerable.Range(0, 8).Select(i => ($"hemisphereLights[{i}].direction", $"hemisphereLights[{i}].skyColor", $"hemisphereLights[{i}].groundColor")).ToArray();

    // ── per object ──

    public void BindObject(in Matrix4x4 model, in Matrix4x4 normalWorld, in Matrix4x4 view)
    {
        // three's own matrices when the draw's object is known: modelViewMatrix = camera.matrixWorldInverse × matrixWorld
        // and the normal matrix computed in double like three (float products here would move depth by an ulp — enough to
        // flip which of two coplanar surfaces wins the depth test)
        if (MeshRenderer.CurrentTag is Object3D o && ThreeFrame.Current.Camera is { } cam && LaneKind != Lane.Instanced)
        {
            _mv.multiplyMatrices(cam.matrixWorldInverse, o.matrixWorld);
            _nm.getNormalMatrix(_mv);
            M4("modelMatrix", o.matrixWorld);
            M4("modelViewMatrix", _mv);
            M3("normalMatrix", _nm);
            return;
        }
        M4("modelMatrix", model);
        M4("modelViewMatrix", model * view);
        // 3x3 parts only: the inverse-transpose carries the translation in its 4th column, which must not leak in
        var n3 = new Matrix4x4(normalWorld.M11, normalWorld.M12, normalWorld.M13, 0, normalWorld.M21, normalWorld.M22, normalWorld.M23, 0,
                               normalWorld.M31, normalWorld.M32, normalWorld.M33, 0, 0, 0, 0, 1);
        var v3 = new Matrix4x4(view.M11, view.M12, view.M13, 0, view.M21, view.M22, view.M23, 0, view.M31, view.M32, view.M33, 0, 0, 0, 0, 1);
        M3Of("normalMatrix", n3 * v3);
    }

    private readonly Matrix4 _mv = new();
    private readonly Matrix3 _nm = new();

    /// <summary>[batching] What <see cref="BindObject"/> binds for one object (static lanes), as an item of a batch:
    /// modelMatrix (16 floats), modelViewMatrix (16), normalMatrix columns (3 × vec4) — the same float values.</summary>
    public void WriteObject(Span<float> d, in Matrix4x4 model, in Matrix4x4 view, object? tag)
    {
        if (tag is Object3D o && ThreeFrame.Current.Camera is { } cam)
        {
            _mv.multiplyMatrices(cam.matrixWorldInverse, o.matrixWorld);
            _nm.getNormalMatrix(_mv);
            var mw = o.matrixWorld.ToNumerics();
            var mv = _mv.ToNumerics();
            System.Runtime.InteropServices.MemoryMarshal.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(d[..16]), in mw);
            System.Runtime.InteropServices.MemoryMarshal.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(d.Slice(16, 16)), in mv);
            var e = _nm.elements;
            d[32] = (float)e[0];
            d[33] = (float)e[1];
            d[34] = (float)e[2];
            d[35] = 0;
            d[36] = (float)e[3];
            d[37] = (float)e[4];
            d[38] = (float)e[5];
            d[39] = 0;
            d[40] = (float)e[6];
            d[41] = (float)e[7];
            d[42] = (float)e[8];
            d[43] = 0;
            return;
        }
        var m = model;
        var mvf = model * view;
        System.Runtime.InteropServices.MemoryMarshal.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(d[..16]), in m);
        System.Runtime.InteropServices.MemoryMarshal.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(d.Slice(16, 16)), in mvf);
        // MeshRenderer's normal matrix (inverse transpose of the world matrix), 3x3 parts only, then × the view's 3x3
        var nw = Matrix4x4.Invert(model, out var inv) ? Matrix4x4.Transpose(inv) : model;
        var n3 = new Matrix4x4(nw.M11, nw.M12, nw.M13, 0, nw.M21, nw.M22, nw.M23, 0, nw.M31, nw.M32, nw.M33, 0, 0, 0, 0, 1);
        var v3 = new Matrix4x4(view.M11, view.M12, view.M13, 0, view.M21, view.M22, view.M23, 0, view.M31, view.M32, view.M33, 0, 0, 0, 0, 1);
        var nm = n3 * v3;
        d[32] = nm.M11;
        d[33] = nm.M12;
        d[34] = nm.M13;
        d[35] = 0;
        d[36] = nm.M21;
        d[37] = nm.M22;
        d[38] = nm.M23;
        d[39] = 0;
        d[40] = nm.M31;
        d[41] = nm.M32;
        d[42] = nm.M33;
        d[43] = 0;
    }

    // ── material (three's refreshMaterialUniforms, + custom uniforms) ──

    public void BindMaterial(EngineMatInfo info, in Matrix4x4 view)
    {
        var mb = info.Bridge;
        var m = mb.Material;
        var tf = ThreeFrame.Current;
        if (_dfgLut != null)
            TE(ProgramBuilder.DfgTextureName, _dfgLut, DfgTexture);
        B("receiveShadow", info.ReceiveShadow);
        switch (m)
        {
            case ShaderMaterial:
                break;
            case LineDashedMaterial ld:
                C("diffuse", ld.color);
                F("opacity", ld.opacity);
                Map("map", ld.map);
                F("dashSize", ld.dashSize);
                F("totalSize", ld.dashSize + ld.gapSize);
                F("scale", ld.scale);
                break;
            case LineBasicMaterial lb:
                C("diffuse", lb.color);
                F("opacity", lb.opacity);
                Map("map", lb.map);
                break;
            case PointsMaterial pm:
                C("diffuse", pm.color);
                F("opacity", pm.opacity);
                F("size", pm.size * tf.PixelRatio);
                F("scale", tf.DrawingBufferHeight * 0.5);
                if (pm.map != null)
                {
                    T("map", pm.map);
                    if (pm.map.matrixAutoUpdate)
                        pm.map.updateMatrix();
                    M3("uvTransform", pm.map.matrix);
                }
                Map("alphaMap", pm.alphaMap);
                if (pm.alphaTest > 0)
                    F("alphaTest", pm.alphaTest);
                break;
            case SpriteMaterial sp:
                C("diffuse", sp.color);
                F("opacity", sp.opacity);
                F("rotation", sp.rotation);
                Map("map", sp.map);
                Map("alphaMap", sp.alphaMap);
                if (sp.alphaTest > 0)
                    F("alphaTest", sp.alphaTest);
                var c = info.SpriteCenter;
                V2("center", c?.x ?? 0.5, c?.y ?? 0.5);
                break;
            case ShadowMaterial sh:
                C("color", sh.color);
                F("opacity", sh.opacity);
                break;
            case MeshDistanceMaterial dm:
                // refreshUniformsCommon + refreshUniformsDistance (the light of the point-light shadow pass using it)
                Common(dm);
                if (dm._light is { } pl)
                {
                    var lp = pl.matrixWorld.elements;
                    V3("referencePosition", lp[12], lp[13], lp[14]);
                    F("nearDistance", pl.shadow.camera.near);
                    F("farDistance", pl.shadow.camera.far);
                }
                break;
            default:
                Common(m);
                if (m is MeshToonMaterial)
                    T("gradientMap", m.gradientMap);
                if (m is MeshPhongMaterial)
                {
                    C("specular", m.specular);
                    F("shininess", Math.Max(m.shininess, 1e-4));
                }
                if (m is MeshStandardMaterial)
                {
                    F("metalness", m.metalness);
                    Map("metalnessMap", m.metalnessMap);
                    F("roughness", m.roughness);
                    Map("roughnessMap", m.roughnessMap);
                    if (m is MeshPhysicalMaterial ph)
                        Physical(ph);
                }
                if (m is MeshMatcapMaterial)
                    T("matcap", m.matcap);
                if (m is MeshBasicMaterial or MeshLambertMaterial or MeshPhongMaterial or MeshStandardMaterial)
                    EnvMap(m, tf);
                break;
        }
        // custom uniforms (ShaderMaterial.uniforms / onBeforeCompile's shader.uniforms)
        var cu = mb.CustomUniforms;
        if (cu != null && m.fog && tf.Fog != null)
            RefreshFogUniforms(cu, tf);
        if (cu != null)
        foreach (var (name, uni) in mb.UploadList())
        {
            if (uni.IsNumber)
                F(name, uni.Number);
            else
                Custom(name, uni.value);
        }
        // material clipping planes after the global ones
        if (m.clippingPlanes != null)
        {
            int i = _clipBase;
            foreach (var pl in m.clippingPlanes)
                SetClipPlane(i++, pl, view);
        }
    }

    /// <summary>three's <c>refreshFogUniforms</c>: a fog-enabled material's own fog uniforms (UniformsLib.fog) take the
    /// scene fog (colour in the output colour space when drawing to the screen).</summary>
    private static void RefreshFogUniforms(Uniforms cu, ThreeFrame tf)
    {
        var map = cu.Map;
        if (map.TryGetValue("fogColor", out var fc))
        {
            if (fc.value is Color c)
                c.setRGB(tf.FogColorUniform.X, tf.FogColorUniform.Y, tf.FogColorUniform.Z);
            else
                fc.value = new Color(tf.FogColorUniform.X, tf.FogColorUniform.Y, tf.FogColorUniform.Z);
        }
        if (tf.Fog is Fog f)
        {
            if (map.TryGetValue("fogNear", out var n))
                n.number = f.near;
            if (map.TryGetValue("fogFar", out var fa))
                fa.number = f.far;
        }
        else if (tf.Fog is FogExp2 e && map.TryGetValue("fogDensity", out var dd))
            dd.number = e.density;
    }

    private readonly Matrix4 _envM4 = new();
    private readonly Matrix3 _envM3 = new();
    /// <summary>three's envMap uniforms (refreshUniformsCommon + setProgram's <c>scene.environmentIntensity</c>).</summary>
    private void EnvMap(Material m, ThreeFrame tf)
    {
        if (!Has("envMap"))
            return;
        bool envUser = m is MeshStandardMaterial or MeshLambertMaterial or MeshPhongMaterial;
        bool sceneEnv = m.envMap == null && envUser && tf.Environment != null;
        var env = m.envMap != null ? EnvMaps.Get(m.envMap) : sceneEnv ? tf.Environment : null;
        if (env == null)
            return;
        T("envMap", env);
        _envM3.setFromMatrix4(_envM4.makeRotationFromEuler(sceneEnv ? tf.EnvironmentRotation : m.envMapRotation)).transpose();
        M3("envMapRotation", _envM3);
        F("reflectivity", m is MeshPhysicalMaterial ph ? ph.reflectivity : m.reflectivity);
        F("refractionRatio", m.refractionRatio);
        if (sceneEnv)
            F("envMapIntensity", tf.EnvironmentIntensity);
        else if (envUser)
            F("envMapIntensity", m.envMapIntensity);
    }

    private void Common(Material m)
    {
        F("opacity", m.opacity);
        C("diffuse", m.color);
        CScaled("emissive", m.emissive, m.emissiveIntensity);
        Map("map", m.map);
        Map("alphaMap", m.alphaMap);
        if (m.bumpMap != null)
        {
            Map("bumpMap", m.bumpMap);
            F("bumpScale", FlipSided ? -m.bumpScale : m.bumpScale);
        }
        if (m.normalMap != null)
        {
            Map("normalMap", m.normalMap);
            double sx = m.normalScale.x, sy = m.normalScale.y;
            if (FlipSided)
            {
                sx = -sx;
                sy = -sy;
            }
            V2("normalScale", sx, sy);
        }
        if (m.displacementMap != null)
        {
            Map("displacementMap", m.displacementMap);
            F("displacementScale", m.displacementScale);
            F("displacementBias", m.displacementBias);
        }
        Map("emissiveMap", m.emissiveMap);
        Map("specularMap", m.specularMap);
        if (m.alphaTest > 0)
            F("alphaTest", m.alphaTest);
        if (m.lightMap != null)
        {
            Map("lightMap", m.lightMap);
            F("lightMapIntensity", m.lightMapIntensity);
        }
        if (m.aoMap != null)
        {
            Map("aoMap", m.aoMap);
            F("aoMapIntensity", m.aoMapIntensity);
        }
    }

    private void Physical(MeshPhysicalMaterial m)
    {
        F("ior", m.ior);
        if (m.sheen > 0)
        {
            CScaled("sheenColor", m.sheenColor, m.sheen);
            F("sheenRoughness", m.sheenRoughness);
            Map("sheenColorMap", m.sheenColorMap);
            Map("sheenRoughnessMap", m.sheenRoughnessMap);
        }
        if (m.clearcoat > 0)
        {
            F("clearcoat", m.clearcoat);
            F("clearcoatRoughness", m.clearcoatRoughness);
            Map("clearcoatMap", m.clearcoatMap);
            Map("clearcoatRoughnessMap", m.clearcoatRoughnessMap);
            if (m.clearcoatNormalMap != null)
            {
                Map("clearcoatNormalMap", m.clearcoatNormalMap);
                double sx = m.clearcoatNormalScale.x, sy = m.clearcoatNormalScale.y;
                if (FlipSided)
                {
                    sx = -sx;
                    sy = -sy;
                }
                V2("clearcoatNormalScale", sx, sy);
            }
        }
        if (m.iridescence > 0)
        {
            F("iridescence", m.iridescence);
            F("iridescenceIOR", m.iridescenceIOR);
            F("iridescenceThicknessMinimum", m.iridescenceThicknessRange[0]);
            F("iridescenceThicknessMaximum", m.iridescenceThicknessRange[1]);
            Map("iridescenceMap", m.iridescenceMap);
            Map("iridescenceThicknessMap", m.iridescenceThicknessMap);
        }
        F("specularIntensity", m.specularIntensity);
        C("specularColor", m.specularColor);
        Map("specularColorMap", m.specularColorMap);
        Map("specularIntensityMap", m.specularIntensityMap);
    }
}

/// <summary>Static (one draw per object) variant.</summary>
internal sealed class ThreeStaticProgram : MeshShader, IExplicitInstancing
{
    private readonly ProgramSet _set;
    private readonly ProgramBinder _b;
    private Matrix4x4 _view;
    public ThreeStaticProgram(ProgramSet set, string name, string vs, string fs) : base(name)
    {
        _set = set;
        Load(vs, fs);
        _b = new ProgramBinder(this, ProgramBinder.Lane.Static) { FlipSided = set.Params.FlipSided };
    }
    public override InstancedMeshShader? InstancedVariant => _set.UserGlsl ? null : _set.Instanced;
    public InstancedMeshShader? ExplicitInstancedVariant => _set.Instanced;
    public override SkinnedMeshShader? SkinnedVariant => _set.Skinned;
    internal override BatchedMeshShader? BatchedVariant => _set.BatchedObjects;   // [batching]
    public override void SetFrame(in FrameParams f)
    {
        _view = f.View;
        _b.BindFrame(f);
    }
    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, EMaterial material)
    {
        _b.BindObject(model, normalMatrix, _view);
        if (MaterialBridge.Info(material) is { } info)
            _b.BindMaterial(info, _view);
    }
}

/// <summary>Instanced variant (per-instance world matrices at 5–8, colour at 13).</summary>
internal sealed class ThreeInstancedProgram : InstancedMeshShader
{
    private readonly ProgramBinder _b;
    private readonly ProgramSet _set;
    private Matrix4x4 _view;
    internal override BatchedMeshShader? BatchedVariant => _set.BatchedInstances;   // [batching]
    public ThreeInstancedProgram(ProgramSet set, string name, string vs, string fs) : base(name)
    {
        _set = set;
        Load(vs, fs);
        _b = new ProgramBinder(this, ProgramBinder.Lane.Instanced) { FlipSided = set.Params.FlipSided };
    }
    public override void SetFrame(in FrameParams f)
    {
        _view = f.View;
        _b.BindFrame(f);
    }
    public override void SetMaterial(EMaterial material)
    {
        if (MaterialBridge.Info(material) is { } info)
            _b.BindMaterial(info, _view);
    }
}

/// <summary>Skinned variant (engine joint palette, <c>u_joints</c>).</summary>
internal sealed class ThreeSkinnedProgram : SkinnedMeshShader
{
    private readonly ProgramBinder _b;
    private Matrix4x4 _view;
    public ThreeSkinnedProgram(ProgramSet set, string name, string vs, string fs) : base(name)
    {
        Load(vs, fs);
        _b = new ProgramBinder(this, ProgramBinder.Lane.Skinned) { FlipSided = set.Params.FlipSided };
    }
    public override void SetFrame(in FrameParams f)
    {
        _view = f.View;
        _b.BindFrame(f);
    }
    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, EMaterial material)
    {
        _b.BindObject(model, normalMatrix, _view);
        if (MaterialBridge.Info(material) is { } info)
            _b.BindMaterial(info, _view);
    }
}

/// <summary>[batching] Automatic-batch variant (lane 3: objects, per-object matrices from the item buffer; lane 4:
/// InstancedMesh instances, instanceMatrix + instanceColor from the item buffer). Frame and material uniforms bind exactly
/// like the static / instanced variants.</summary>
internal sealed class ThreeBatchedProgram : BatchedMeshShader
{
    private readonly ProgramBinder _b;
    private readonly bool _instances;
    private Matrix4x4 _view;
    public ThreeBatchedProgram(ProgramSet set, string name, string vs, string fs, bool instances) : base(name)
    {
        _instances = instances;
        _batchIds = instances && set.Params.Batching;
        _derivatives = ProgramBuilder.DerivativeFree(set.Params, set.FragmentSource);
        Load(vs, fs);
        _b = new ProgramBinder(this, instances ? ProgramBinder.Lane.Instanced : ProgramBinder.Lane.Static) { FlipSided = set.Params.FlipSided };
        _b.TUnit("bdvItems", ItemUnit);   // the binder made the program current
    }
    public override int ItemFloats => _batchIds ? 24 : _instances ? 20 : 44;
    private readonly ProgramBuilder.DerivativeUse_ _derivatives;
    public override bool MergeSafeFor(EMaterial material)
    {
        if (_derivatives == ProgramBuilder.DerivativeUse_.None)
            return true;
        if (_derivatives == ProgramBuilder.DerivativeUse_.Uses)
            return false;
        // physical lighting: roughness ≥ 1 (no map) clamps the derivative term away; alpha-to-coverage uses fwidth
        return MaterialBridge.Info(material)?.Bridge.Material is { } m && m.roughness >= 1 && m.roughnessMap == null && !m.alphaToCoverage;
    }
    public override bool Instanced => _instances;
    public override bool BatchIds => _batchIds;
    private readonly bool _batchIds;
    public override void SetFrame(in FrameParams f)
    {
        _view = f.View;
        _b.BindFrame(f);
    }
    public override void SetMaterial(EMaterial material)
    {
        if (MaterialBridge.Info(material) is { } info)
            _b.BindMaterial(info, _view);
    }
    public override void WriteObject(Span<float> dst, in Matrix4x4 world, in Matrix4x4 view, object? tag) => _b.WriteObject(dst, world, view, tag);
}

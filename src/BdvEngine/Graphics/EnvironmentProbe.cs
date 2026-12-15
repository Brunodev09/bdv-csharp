using System.Diagnostics;
using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>Image-based lighting of a <see cref="WorldEnvironment"/> (<see cref="WorldEnvironment.Ibl"/>): the probe that
/// lights the physical materials, a scene-wide intensity and a rotation (three.js <c>scene.environment</c>,
/// <c>environmentIntensity</c>, <c>environmentRotation</c>). Materials scale it further with <see cref="Material.EnvIntensity"/>.</summary>
public sealed class ImageBasedLighting
{
    /// <summary>The environment (null = no image-based light; <see cref="WorldEnvironment.Reflections"/> then still gives a
    /// cheap reflection gradient).</summary>
    public EnvironmentProbe? Probe;
    /// <summary>Scene-wide multiplier of the probe's diffuse and specular light.</summary>
    public float Intensity = 1f;
    /// <summary>Orientation of the environment in the world (rotate a captured sky without recapturing).</summary>
    public Quaternion Rotation = Quaternion.Identity;
    /// <summary>World direction → probe direction (shader side).</summary>
    internal Matrix4x4 RotationMatrix => Rotation.IsIdentity ? Matrix4x4.Identity : Matrix4x4.CreateFromQuaternion(Quaternion.Inverse(Rotation));
}

/// <summary>
/// A captured, prefiltered environment for image-based lighting — what the physical materials reflect and are lit by.
///
/// <code>
/// var probe = new EnvironmentProbe(128);
/// probe.Capture(skyDomeRoot, w.Environment, cameraPosition);   // render any subtree (a sky dome, a room) into a cube
/// probe.CaptureSky(w.Environment);                              // or the engine's procedural sky
/// probe.FromEquirect(panoramaTexture);                          // or a panorama (linear HDR or sRGB)
/// w.Environment.Ibl.Probe = probe;                              // every physical material now uses it
/// </code>
///
/// <para>One cube texture holds everything the shader needs: level 0 is the mirror reflection, levels 1 … n−1 the radiance
/// convolved with the GGX lobe of perceptual roughness 2^((k − n + 1) / 2) — the lobe's width doubles as the resolution
/// halves, so each level holds exactly the detail it needs, down to roughness 1 at 8² (importance sampled from the capture's own mip chain,
/// "filtered importance sampling", so even 64 samples per texel come out noise-free), and level n the cosine-convolved
/// irradiance. Sampling is seamless across faces and trilinear between roughness levels; the shader needs one cube and
/// one 2D table (<see cref="BrdfLut"/>).</para>
///
/// <para>Re-capture whenever the sky changes (a time-of-day step, weather): a 128² probe costs ≈ 1 ms of GPU (six face
/// renders of the source, ~30 small passes) and no CPU work beyond issuing them. The capture renders linear HDR with the
/// environment's lights, fog and sky, without this probe (no feedback) and, unless <see cref="CaptureShadows"/>, without
/// shadow maps. Runs on both backends through the engine's GL-shaped context (fragment passes; no compute needed).</para>
/// </summary>
public sealed partial class EnvironmentProbe : IDisposable
{
    /// <summary>Face size of level 0 (power of two, 16 … 1024).</summary>
    public int Size
    {
        get;
    }
    /// <summary>GGX roughness levels (level 0 = mirror … last = roughness 1); the irradiance level follows them.</summary>
    public int GgxLevels
    {
        get;
    }
    /// <summary>The prefiltered environment (bound on <see cref="SurfaceGlsl.UnitEnvMap"/> by the physical programs). A
    /// time-sliced bake swaps a new texture in when it completes.</summary>
    public Texture Cube
    {
        get; private set;
    }
    /// <summary>Capture centre for <see cref="Capture"/> without an explicit position.</summary>
    public Vector3 Position;
    public float Near = 0.1f, Far = 2000f;
    /// <summary>Render the environment's sun / spot shadow maps while capturing (off: faster; skies don't need them).</summary>
    public bool CaptureShadows;
    /// <summary>Importance samples per texel of the roughness levels / of the irradiance level.</summary>
    public int Samples = 96, IrradianceSamples = 512;

    /// <summary>True once something was captured / loaded.</summary>
    public bool IsReady
    {
        get; private set;
    }
    /// <summary>Bumped by every bake.</summary>
    public int Version
    {
        get; private set;
    }
    /// <summary>CPU time of the last bake (issuing the face renders and filter passes), ms.</summary>
    public double LastBakeCpuMs
    {
        get; private set;
    }

    internal float GgxLodRange => GgxLevels - 1;
    internal float IrradianceLod => GgxLevels;

    private readonly Texture _source;   // the capture, with a full mip chain (the filter's input)
    private uint _fbo, _depth;
    private ProbeShader? _filter;
    private MeshRenderer? _renderer;
    private readonly Camera _cam = new();
    private SimObject? _empty;
    private uint _vao;

    public EnvironmentProbe(int size = 128)
    {
        if (size < 16 || size > 1024 || (size & (size - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(size), "a power of two in 16 … 1024");
        Size = size;
        GgxLevels = Math.Max(2, (int)Math.Log2(size / 8) + 1);   // down to 8² (roughness 1)
        Cube = Texture.CreateCube("bdv_env_probe", size, TexelType.HalfFloat, GgxLevels + 1);
        int srcMips = (int)Math.Log2(size) + 1;
        _source = Texture.CreateCube("bdv_env_capture", size, TexelType.HalfFloat, srcMips);
    }

    private static Texture? _fallback;
    /// <summary>A 1² black cube bound when no probe is (keeps every program's bindings complete).</summary>
    internal static Texture Fallback
    {
        get
        {
            if (_fallback != null)
                return _fallback;
            _fallback = Texture.CreateCube("bdv_env_fallback", 1, TexelType.HalfFloat, 1);
            Span<float> black = stackalloc float[4];
            for (int f = 0; f < 6; f++)
                _fallback.SetFace(f, 0, black);
            return _fallback;
        }
    }

    // GL cube faces: +X, −X, +Y, −Y, +Z, −Z — look direction and up of the face camera (GL's major-axis table)
    private static readonly Vector3[] Fwd = { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ };
    private static readonly Vector3[] Up = { -Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ, -Vector3.UnitY, -Vector3.UnitY };

    /// <summary>The engine's procedural sky (or the flat <see cref="WorldEnvironment.Sky"/> colour), lit by the environment.</summary>
    public void CaptureSky(WorldEnvironment env) => Capture(null, env, Position);

    /// <summary>Render <paramref name="root"/> (any subtree: a sky dome, a whole room, the world) from
    /// <paramref name="position"/> (default <see cref="Position"/>) into the probe, then prefilter it — all now. The background
    /// is the environment's sky (gradient if enabled, else <see cref="WorldEnvironment.Sky"/>).</summary>
    public void Capture(SimObject? root, WorldEnvironment env, Vector3? position = null)
    {
        Gfx.Rhi?.BeginSync();   // [malleus-perf] a capture: every draw happens (never deferred by RhiGl.AsyncPipelines)
        try
        {
            CaptureCore(root, env, position);
        }
        finally { Gfx.Rhi?.EndSync(); }
    }

    private void CaptureCore(SimObject? root, WorldEnvironment env, Vector3? position)
    {
        var sw = Stopwatch.StartNew();
        _sliced = false;
        BeginCapture(root, env, position);
        while (Step())
        {
        }
        LastBakeCpuMs = sw.Elapsed.TotalMilliseconds;
    }

    /// <summary>
    /// Start a time-sliced bake: each <see cref="Step"/> (call it once a frame) does one stage — the six face renders, the
    /// mip chain, one roughness level, the irradiance level — writing into a back cube; materials keep the previous
    /// environment until the last stage swaps it in. A 128² probe is 8 stages of ≈ ½–1 ms CPU each instead of one 4–10 ms
    /// spike (a sky that follows the time of day re-bakes without a hitch). Starting a new bake abandons an unfinished one.
    /// </summary>
    public void BeginCapture(SimObject? root, WorldEnvironment env, Vector3? position = null)
    {
        _ = Compute();   // storage usage re-creates the textures: before anything is written into them
        _root = root;
        _env = env;
        _pos = position ?? Position;
        _stage = 0;
        _sliced = true;
    }

    /// <summary>True while a bake started with <see cref="BeginCapture"/> is unfinished.</summary>
    public bool IsBaking => _env != null;

    /// <summary>Run the next stage of the bake; false when there was nothing (left) to do.</summary>
    public bool Step()
    {
        if (_env == null)
            return false;
        var sw = Stopwatch.StartNew();
        var gl = Gfx.Ctx;
        Save(gl, out int prevFbo, out var vp);
        EnsureTargets(gl);
        var target = _sliced && IsReady ? (_back ??= Texture.CreateCube("bdv_env_probe_back", Size, TexelType.HalfFloat, GgxLevels + 1)) : Cube;
        int ggxEnd = 2 + GgxLevels;
        var comp = Compute();   // [WebGPU] compute dispatches; GL: fragment passes
        if (_stage == 0)
            RenderFaces(gl);
        else if (_stage == 1)
        {
            _ = Materials3D.White;
            if (comp != null)
                ComputeMips(comp);
            else
                _source.GenerateMipmaps();
        }
        else if (_stage < ggxEnd)
        {
            if (comp != null)
                ComputeLevels(comp, target, _stage - 2, _stage - 2);
            else
                FilterLevel(gl, target, _stage - 2);
        }
        else
        {
            if (comp != null)
                ComputeLevels(comp, target, GgxLevels, GgxLevels);
            else
                FilterLevel(gl, target, GgxLevels);   // irradiance
            if (!ReferenceEquals(target, Cube))
            {
                var front = Cube;
                Cube = target;
                _back = front;
            }
            IsReady = true;
            Version++;
            _env = null;
            _root = null;
        }
        _stage++;
        Restore(gl, prevFbo, vp);
        LastStepCpuMs = sw.Elapsed.TotalMilliseconds;
        if (Profile)
            Console.WriteLine($"[probe] stage {_stage - 1}: {LastStepCpuMs:F2} ms");
        return _env != null;
    }

    private static readonly bool Profile = Environment.GetEnvironmentVariable("BDV_PROBE_PROFILE") == "1";
    /// <summary>CPU time of the last <see cref="Step"/>, ms.</summary>
    public double LastStepCpuMs
    {
        get; private set;
    }

    private SimObject? _root;
    private WorldEnvironment? _env;
    private Vector3 _pos;
    private int _stage;
    private bool _sliced;
    private Texture? _back;

    private void RenderFaces(GfxContext gl)
    {
        var env = _env!;
        var pos = _pos;
        var r = _renderer ??= new MeshRenderer();
        var savedProbe = env.Ibl.Probe;
        bool savedShadows = env.Shadows.Enabled;
        env.Ibl.Probe = null;
        if (!CaptureShadows)
            env.Shadows.Enabled = false;
        try
        {
            r.ForceHdr = true;
            _cam.Position = pos;
            _cam.Near = Near;
            _cam.Far = Far;
            _cam.FieldOfView = MathF.PI / 2f;
            r.ProjectionOverride = Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 2f, 1f, Near, Far);
            var sky = env.Sky;
            for (int f = 0; f < 6; f++)
            {
                gl.BindFramebuffer(FramebufferTarget.Framebuffer, FaceFbo(gl, f));
                gl.Viewport(0, 0, (uint)Size, (uint)Size);
                gl.Disable(EnableCap.ScissorTest);
                gl.ClearColor(sky.X, sky.Y, sky.Z, 1f);
                gl.DepthMask(true);
                gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
                gl.Enable(EnableCap.DepthTest);
                gl.DepthFunc(DepthFunction.Lequal);
                _cam.Target = pos + Fwd[f];
                _cam.Up = Up[f];
                r.ViewOverride = Matrix4x4.CreateLookAt(pos, pos + Fwd[f], Up[f]);
                r.RenderRoot(_root ?? (_empty ??= new SimObject(-1, "bdv_probe_empty")), null, _cam, env, Size, Size);
            }
        }
        finally
        {
            r.ForceHdr = false;
            r.ViewOverride = null;
            r.ProjectionOverride = null;
            env.Ibl.Probe = savedProbe;
            env.Shadows.Enabled = savedShadows;
        }
    }

    private readonly uint[] _faceFbos = new uint[6];
    private uint FaceFbo(GfxContext gl, int f)
    {
        if (_faceFbos[f] != 0)
            return _faceFbos[f];
        uint fb = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fb);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.TextureCubeMapPositiveX + f, _source.GlHandle, 0);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthAttachment, RenderbufferTarget.Renderbuffer, _depth);
        return _faceFbos[f] = fb;
    }

    /// <summary>Prefilter an existing cube texture (any size; sampled with its own mips if it has them).</summary>
    public void FromCube(Texture cube)
    {
        if (!cube.IsCube)
            throw new ArgumentException("not a cube texture", nameof(cube));
        Convert(cube, 0);
    }

    /// <summary>Prefilter an equirectangular panorama (row 0 = straight up, u = 0 at −X turning toward −Z … +X).</summary>
    public void FromEquirect(Texture panorama) => Convert(panorama, 3);

    private void Convert(Texture src, int mode)
    {
        var sw = Stopwatch.StartNew();
        var gl = Gfx.Ctx;
        _ = Fallback;
        _ = Materials3D.White;   // created before any unit is bound (creation binds to the active unit)
        _ = Compute();   // storage usage re-creates the textures: before anything is written into them
        Save(gl, out int prevFbo, out var vp);
        EnsureTargets(gl);
        var s = _filter ??= new ProbeShader();
        BeginPasses(gl, s);
        if (mode == 3)
        {
            src.Activate(1);
            s.SetUniform(s.Pano, 1);
            Fallback.Activate(0);
        }
        else
        {
            src.Activate(0);
            s.SetUniform(s.Pano, 1);
            Materials3D.White.Activate(1);
        }
        s.SetUniform(s.Src, 0);
        s.SetUniform(s.Mode, mode);
        s.SetUniform(s.SrcLod, 0f);
        for (int f = 0; f < 6; f++)
            Pass(gl, s, _source, f, 0);
        EndPasses(gl);
        Filter(gl);
        Restore(gl, prevFbo, vp);
        LastBakeCpuMs = sw.Elapsed.TotalMilliseconds;
    }

    private void EnsureTargets(GfxContext gl)
    {
        if (_fbo != 0)
            return;
        _fbo = gl.GenFramebuffer();
        _depth = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _depth);
        gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.DepthComponent24, (uint)Size, (uint)Size);
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, 0);
        _vao = gl.GenVertexArray();
    }

    /// <summary>Capture → mip chain → GGX levels + irradiance level of <see cref="Cube"/>, now.</summary>
    private void Filter(GfxContext gl)
    {
        _ = Materials3D.White;
        if (Compute() is { } comp)
        {
            ComputeMips(comp);
            ComputeLevels(comp, Cube, 0, GgxLevels);
            IsReady = true;
            Version++;
            return;
        }
        _source.GenerateMipmaps();
        for (int k = 0; k <= GgxLevels; k++)
            FilterLevel(gl, Cube, k);
        IsReady = true;
        Version++;
    }

    /// <summary>One level of <paramref name="target"/> from the capture's mip chain: 0 = mirror copy, 1 … M = GGX, M + 1 =
    /// irradiance.</summary>
    private void FilterLevel(GfxContext gl, Texture target, int k)
    {
        var s = _filter ??= new ProbeShader();
        BeginPasses(gl, s);
        _source.Activate(0);
        Materials3D.White.Activate(1);
        s.SetUniform(s.Src, 0);
        s.SetUniform(s.Pano, 1);
        s.SetUniform(s.TexelSolid, 4f * MathF.PI / (6f * Size * Size));
        s.SetUniform(s.MaxLod, (float)Math.Log2(Size));
        s.SetUniform(s.SrcLod, 0f);
        if (k >= GgxLevels)
        {
            s.SetUniform(s.Mode, 2);
            s.SetUniform(s.Samples, IrradianceSamples);
        }
        else
        {
            float rough = k == 0 ? 0f : MathF.Pow(2f, (k - (GgxLevels - 1)) * 0.5f);   // see physEnvLod: lobe width doubles per mip
            s.SetUniform(s.Mode, k == 0 ? 0 : 1);
            s.SetUniform(s.Rough, rough);
            s.SetUniform(s.Samples, Samples);
        }
        for (int f = 0; f < 6; f++)
            Pass(gl, s, target, f, k);
        EndPasses(gl);
    }

    private void BeginPasses(GfxContext gl, ProbeShader s)
    {
        gl.Disable(EnableCap.DepthTest);
        gl.DepthMask(false);
        gl.Disable(EnableCap.Blend);
        gl.Disable(EnableCap.CullFace);
        gl.Disable(EnableCap.ScissorTest);
        s.Use();
        gl.BindVertexArray(_vao);
    }

    private void EndPasses(GfxContext gl)
    {
        gl.BindVertexArray(0);
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.DepthMask(true);
        gl.Enable(EnableCap.DepthTest);
        gl.Enable(EnableCap.CullFace);
    }

    // one framebuffer per (target, face, level), made once: switching framebuffers is cheaper than re-attaching (WebGPU)
    private readonly Dictionary<(uint tex, int face, int level), uint> _passFbos = new();
    private uint PassFbo(GfxContext gl, Texture target, int face, int level)
    {
        if (_passFbos.TryGetValue((target.GlHandle, face, level), out var f))
            return f;
        f = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, f);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.TextureCubeMapPositiveX + face, target.GlHandle, level);
        _passFbos[(target.GlHandle, face, level)] = f;
        return f;
    }

    private void Pass(GfxContext gl, ProbeShader s, Texture target, int face, int level)
    {
        int sz = Math.Max(1, Size >> level);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, PassFbo(gl, target, face, level));
        gl.Viewport(0, 0, (uint)sz, (uint)sz);
        s.SetUniform(s.Face, face);
        gl.DrawArrays(PrimitiveType.Triangles, 0, 3);
        GLStats.IncDrawCalls(3);
    }

    private static void Save(GfxContext gl, out int fbo, out (int x, int y, int w, int h) vp)
    {
        gl.GetInteger((GetPName)0x8CA6, out fbo);
        Span<int> v = stackalloc int[4];
        gl.GetInteger(GetPName.Viewport, v);
        vp = (v[0], v[1], v[2], v[3]);
    }

    private static void Restore(GfxContext gl, int fbo, (int x, int y, int w, int h) vp)
    {
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, (uint)fbo);
        gl.Viewport(vp.x, vp.y, (uint)vp.w, (uint)vp.h);
        gl.Enable(EnableCap.Blend);
        gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        Shader.InvalidateCurrentProgram();
    }

    public void Dispose()
    {
        var gl = Gfx.Ctx;
        if (_fbo != 0)
        {
            gl.DeleteFramebuffer(_fbo);
            gl.DeleteRenderbuffer(_depth);
            gl.DeleteVertexArray(_vao);
            _fbo = 0;
        }
        foreach (var f in _passFbos.Values)
            gl.DeleteFramebuffer(f);
        _passFbos.Clear();
        Cube.Dispose();
        _back?.Dispose();
        _source.Dispose();
        foreach (var f in _faceFbos)
        if (f != 0)
            gl.DeleteFramebuffer(f);
        _filter?.Dispose();
        _compute?.Dispose();
        _renderer?.Dispose();
    }

    /// <summary>The probe's passes: copy / equirect conversion, GGX prefilter, irradiance — one program, a mode uniform.</summary>
    private sealed class ProbeShader : Shader
    {
        public readonly Location Src, Pano, Face, Mode, Rough, TexelSolid, MaxLod, Samples, SrcLod;
        public ProbeShader() : base("bdv_env_probe")
        {
            Load(Vs, Fs);
            Src = Uniform("u_src");
            Pano = Uniform("u_pano");
            Face = Uniform("u_face");
            Mode = Uniform("u_mode");
            Rough = Uniform("u_rough");
            TexelSolid = Uniform("u_texelSolid");
            MaxLod = Uniform("u_maxLod");
            Samples = Uniform("u_samples");
            SrcLod = Uniform("u_srcLod");
        }

        private const string Vs = @"#version 410 core
out vec2 v_uv;
void main() {
    vec2 p = vec2(float((gl_VertexID << 1) & 2), float(gl_VertexID & 2));
    v_uv = p;
    gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0);
}";

        private const string Fs = @"#version 410 core
in vec2 v_uv;
out vec4 fragColor;
uniform samplerCube u_src;
uniform sampler2D u_pano;
uniform int u_face, u_mode, u_samples;
uniform float u_rough, u_texelSolid, u_maxLod, u_srcLod;
const float PI = 3.14159265359;

// direction of a face texel (GL cube-map major-axis table; t runs along the stored rows)
vec3 faceDir(int f, vec2 uv) {
    vec2 c = uv * 2.0 - 1.0;
    if (f == 0) return normalize(vec3(1.0, -c.y, -c.x));
    if (f == 1) return normalize(vec3(-1.0, -c.y, c.x));
    if (f == 2) return normalize(vec3(c.x, 1.0, c.y));
    if (f == 3) return normalize(vec3(c.x, -1.0, -c.y));
    if (f == 4) return normalize(vec3(c.x, -c.y, 1.0));
    return normalize(vec3(-c.x, -c.y, -1.0));
}
vec2 hammersley(int i, int n) {
    uint b = uint(i);
    b = (b << 16u) | (b >> 16u);
    b = ((b & 0x55555555u) << 1u) | ((b & 0xAAAAAAAAu) >> 1u);
    b = ((b & 0x33333333u) << 2u) | ((b & 0xCCCCCCCCu) >> 2u);
    b = ((b & 0x0F0F0F0Fu) << 4u) | ((b & 0xF0F0F0F0u) >> 4u);
    b = ((b & 0x00FF00FFu) << 8u) | ((b & 0xFF00FF00u) >> 8u);
    return vec2((float(i) + 0.5) / float(n), float(b) * 2.3283064365386963e-10);
}
mat3 basis(vec3 N) {
    vec3 up = abs(N.z) < 0.999 ? vec3(0.0, 0.0, 1.0) : vec3(1.0, 0.0, 0.0);
    vec3 T = normalize(cross(up, N));
    return mat3(T, cross(N, T), N);
}
// GGX-weighted radiance around N (V = N), filtered importance sampling from the capture's mips
vec3 prefilter(vec3 N, float r) {
    float a = max(r * r, 1e-4), a2 = a * a;
    mat3 tbn = basis(N);
    vec3 sum = vec3(0.0); float w = 0.0;
    for (int i = 0; i < u_samples; i++) {
        vec2 xi = hammersley(i, u_samples);
        float phi = 2.0 * PI * xi.x;
        float cosT = sqrt((1.0 - xi.y) / (1.0 + (a2 - 1.0) * xi.y));
        float sinT = sqrt(1.0 - cosT * cosT);
        vec3 H = tbn * vec3(sinT * cos(phi), sinT * sin(phi), cosT);
        vec3 L = 2.0 * cosT * H - N;
        float NoL = dot(N, L);
        if (NoL <= 0.0) continue;
        float d = cosT * cosT * (a2 - 1.0) + 1.0;
        float D = a2 / (PI * d * d);
        float pdf = D * 0.25;                       // D N.H / (4 V.H), V = N
        float lod = clamp(0.5 * log2(1.0 / (float(u_samples) * pdf * u_texelSolid)) + 1.0, 0.0, u_maxLod);
        sum += textureLod(u_src, L, lod).rgb * NoL;
        w += NoL;
    }
    return sum / max(w, 1e-6);
}
// mean radiance over the cosine lobe = irradiance / pi
vec3 irradiance(vec3 N) {
    mat3 tbn = basis(N);
    vec3 sum = vec3(0.0);
    for (int i = 0; i < u_samples; i++) {
        vec2 xi = hammersley(i, u_samples);
        float phi = 2.0 * PI * xi.x;
        float s = sqrt(xi.y), c = sqrt(1.0 - xi.y);
        vec3 L = tbn * vec3(s * cos(phi), s * sin(phi), c);
        float pdf = max(c, 1e-3) / PI;
        float lod = clamp(0.5 * log2(1.0 / (float(u_samples) * pdf * u_texelSolid)) + 1.0, 0.0, u_maxLod);
        sum += textureLod(u_src, L, lod).rgb;
    }
    return sum / float(u_samples);
}
void main() {
    vec3 dir = faceDir(u_face, v_uv);
    vec3 c;
    if (u_mode == 0) c = textureLod(u_src, dir, u_srcLod).rgb;
    else if (u_mode == 1) c = prefilter(dir, u_rough);
    else if (u_mode == 2) c = irradiance(dir);
    else {
        vec2 uv = vec2(atan(dir.z, dir.x) / (2.0 * PI) + 0.5, acos(clamp(dir.y, -1.0, 1.0)) / PI);
        c = textureLod(u_pano, uv, 0.0).rgb;
    }
    fragColor = vec4(c, 1.0);
}";
    }
}

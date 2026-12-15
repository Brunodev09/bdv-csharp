using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace BdvEngine;

/// <summary>
/// The programs of one <see cref="SurfaceHook"/> source: colour programs per (shading model, variant) and
/// shadow-pass programs, each compiled on first use. Cached by (hook key, source), so every material
/// carrying an equal hook shares them — which is also what keeps hooked materials instancing by
/// (mesh, material).
/// </summary>
internal sealed class SurfaceHookPrograms : IDisposable
{
    /// <summary>[materials] Cache key: the effective hook (global ∘ material) source, the physical feature set, the
    /// material's defines and the <see cref="ShaderGlobals"/> version.</summary>
    private readonly record struct CacheKey(string Key, string Source, int Features, string Defines, int Globals);
    private static readonly Dictionary<CacheKey, SurfaceHookPrograms> _cache = new();

    private readonly SurfaceHook _src;                 // immutable snapshot the programs are built from (EmptyHook when none)
    private readonly bool _hasHook;
    private readonly int _features;
    private readonly string _defines;
    private const int Shadings = 6;
    // [integration] colour programs per (shading, lane, frame variant): a flat array, one slot per SurfaceFrame key
    private readonly MeshShader?[] _color = new MeshShader?[Shadings * 3 * SurfaceFrame.Count];
    private readonly MeshShader?[] _prepass = new MeshShader?[Shadings * 3];   // [perf] camera cutout depth pre-pass
    private readonly ShadowVariantShader?[] _shadowCut = new ShadowVariantShader?[Shadings * 3], _shadowVert = new ShadowVariantShader?[Shadings * 3];
    private bool _disposed;

    private SurfaceHookPrograms(SurfaceHook? snapshot, int features, string defines)
    {
        _src = snapshot ?? SurfaceGlsl.EmptyHook;
        _hasHook = snapshot != null;
        _features = features;
        _defines = defines;
    }

    /// <summary>[materials] True when <paramref name="m"/> draws with a generated surface program instead of a fixed
    /// built-in one: it has a hook, a physical model, defines, or scene-wide <see cref="ShaderGlobals"/> are in effect.</summary>
    internal static bool Routes(Material m) =>
        m.CustomShader == null && (m.SurfaceHook != null || SurfaceGlsl.IsPhysical(m.Shading) || m.HasDefines || ShaderGlobals.Active);

    /// <summary>Feature bits that select the program of <paramref name="m"/> (physical layers; 0 for the legacy models).</summary>
    private static int FeaturesOf(Material m) => SurfaceGlsl.IsPhysical(m.Shading) ? m.PhysicalFeatures : 0;

    /// <summary>Programs for <paramref name="m"/> (cached on the material until its hook, features, defines or the globals change).</summary>
    internal static SurfaceHookPrograms For(Material m)
    {
        var h = m.SurfaceHook;
        int features = FeaturesOf(m);
        int hv = h?.Version ?? 0;
        if (m.HookPrograms is { _disposed: false } p && ReferenceEquals(m.HookProgramsOwner, h) && m.HookProgramsVersion == hv
            && m.HookProgramsFeatures == features && m.HookProgramsDefines == m.DefinesVersion && m.HookProgramsGlobals == ShaderGlobals.Version)
            return p;
        var eff = Effective(h);
        var key = new CacheKey(eff?.Key ?? "", eff?.Fingerprint ?? "", features, m.DefinesGlsl, ShaderGlobals.Version);
        if (!_cache.TryGetValue(key, out p))
        {
            p = new SurfaceHookPrograms(eff == null ? null : Snapshot(eff), features, key.Defines);
            _cache[key] = p;
        }
        if (h != null)
            h._compiled = true;
        m.HookPrograms = p;
        m.HookProgramsOwner = h;
        m.HookProgramsVersion = hv;
        m.HookProgramsFeatures = features;
        m.HookProgramsDefines = m.DefinesVersion;
        m.HookProgramsGlobals = ShaderGlobals.Version;
        return p;
    }

    /// <summary>[wyrdmark-perf-render] The programs <paramref name="m"/> would draw with if its hook were <paramref name="h"/>
    /// (the same cache <see cref="For"/> fills — nothing is assigned to the material).</summary>
    private static SurfaceHookPrograms ForHook(Material m, SurfaceHook h)
    {
        var eff = Effective(h);
        var key = new CacheKey(eff?.Key ?? "", eff?.Fingerprint ?? "", FeaturesOf(m), m.DefinesGlsl, ShaderGlobals.Version);
        if (!_cache.TryGetValue(key, out var p))
        {
            p = new SurfaceHookPrograms(eff == null ? null : Snapshot(eff), key.Features, key.Defines);
            _cache[key] = p;
        }
        return p;
    }

    /// <summary>[wyrdmark-perf-render] Prepare a switch of <paramref name="m"/>'s hook to <paramref name="next"/> without a compile
    /// on the main thread: for every program <paramref name="m"/> has drawn with so far (colour programs per lane and frame
    /// variant, shadow programs), the twin built from <paramref name="next"/> is made on a worker thread with the same pipeline
    /// states (<see cref="Shader.PrepareInBackground"/>). True once all are ready — assigning the hook then draws the next frame
    /// with them. WebGPU only (GL: false). For specialised variants of a hook (code a frame provably never runs, removed).</summary>
    internal static bool PrepareSwitch(Material m, SurfaceHook next)
    {
        if (Gfx.Rhi == null || !Routes(m))
            return false;
        var cur = For(m);
        var q = ForHook(m, next);
        if (ReferenceEquals(q, cur))
            return true;
        bool ready = true;
        int per = SurfaceFrame.Count;
        for (int i = 0; i < cur._color.Length; i++)
        {
            if (cur._color[i]?.DrawnStates is not { Count: > 0 } st)
                continue;
            int sv = i / per;
            ready &= q.Color((MaterialShading)(sv / 3), (SurfaceVariant)(sv % 3), i % per).PrepareInBackground(st);
        }
        for (int i = 0; i < cur._shadowCut.Length; i++)
        {
            if (cur._shadowCut[i]?.DrawnStates is { Count: > 0 } sc && q.Shadow((MaterialShading)(i / 3), (SurfaceVariant)(i % 3), cutout: true) is { } a)
                ready &= a.PrepareInBackground(sc);
            if (cur._shadowVert[i]?.DrawnStates is { Count: > 0 } sv2 && q.Shadow((MaterialShading)(i / 3), (SurfaceVariant)(i % 3), cutout: false) is { } b)
                ready &= b.PrepareInBackground(sv2);
        }
        if (cur._gi != null)
            foreach (var (k, sp) in cur._gi)
                if (sp.DrawnStates is { Count: > 0 } gs && cur._giLayouts != null && cur._giLayouts.TryGetValue(k.layout, out var lay))
                    ready &= q.GpuInstanced(k.s, k.fk, lay, k.dither).PrepareInBackground(gs);
        return ready;
    }

    // global ∘ material hook, composed once per (global hook version, material hook version)
    private static readonly Dictionary<(SurfaceHook g, int gv, int globals, SurfaceHook? h, int hv), SurfaceHook> _composed = new();
    private static SurfaceHook? Effective(SurfaceHook? h)
    {
        var g = ShaderGlobals.Hook;
        if (g == null)
            return h;
        var k = (g, g.Version, ShaderGlobals.Version, h, h?.Version ?? 0);
        if (_composed.TryGetValue(k, out var c))
            return c;
        if (_composed.Count > 256)
            _composed.Clear();
        c = h == null ? g : SurfaceHook.Compose(g.Key + "+" + h.Key, g, h);
        if (h != null && g.Fog != null && h.Fog == null)
            c.Fog = g.Fog;
        _composed[k] = c;
        return c;
    }

    /// <summary>Drop the programs built from an outdated source of <paramref name="key"/>.</summary>
    internal static void Release(string key, string source)
    {
        List<CacheKey>? dead = null;
        foreach (var (k, _) in _cache)
        if (k.Source == source && (k.Key == key || k.Key.EndsWith("+" + key, StringComparison.Ordinal)))
            (dead ??= new()).Add(k);
        if (dead == null)
            return;
        foreach (var k in dead)
        if (_cache.Remove(k, out var p))
            p.Dispose();
    }

    /// <summary>Number of live program sets — for gates and leak checks.</summary>
    internal static int CachedSources => _cache.Count;

    private static SurfaceHook Snapshot(SurfaceHook h) => new(h.Key)
    {
        Uniforms = h.Uniforms,
        Varyings = h.Varyings,
        VertexHelpers = h.VertexHelpers,
        Vertex = h.Vertex,
        WorldVertex = h.WorldVertex,
        FragmentHelpers = h.FragmentHelpers,
        Fragment = h.Fragment,
        Final = h.Final,
        Attributes = h.Attributes,   // [attributes]
        Light = h.Light,
        Fog = h.Fog,
        Clip = h.Clip,   // [materials]
    };

    private string ProgramName(MaterialShading s, SurfaceVariant v, bool shadow) =>
        $"{(_hasHook ? "hook_" + _src.Key : "surf")}_{s.ToString().ToLowerInvariant()}{(_features != 0 ? "_f" + _features.ToString("x") : "")}_{v.ToString().ToLowerInvariant()}{(shadow ? "_shadow" : "")}";

    private MeshShader Color(MaterialShading s, SurfaceVariant v, int frameKey)
    {
        int fk = SurfaceFrame.For(s, frameKey);
        int i = ((int)s * 3 + (int)v) * SurfaceFrame.Count + fk;
        if (_color[i] is { } c)
            return c;
        bool phys = SurfaceGlsl.IsPhysical(s);
        string vs = phys ? SurfaceGlsl.PhysicalVertex(v, _src, _features, _defines, shadow: false) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedVertex(v, _src, shadow: false), _defines);
        string fs = phys ? SurfaceGlsl.PhysicalFragment(s, _features, _defines, _hasHook ? _src : null, fk) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedFragment(s, _src, fk), _defines);
        string name = ProgramName(s, v, false);
        bool unlit = s == MaterialShading.Unlit;
        int pf = phys ? _features : -1;
        MeshShader sh = v switch
        {
            SurfaceVariant.Instanced => new HookedInstancedShader(name, vs, fs, unlit, pf, fk, s),
            SurfaceVariant.Skinned => new HookedSkinnedShader(name, vs, fs, unlit, pf, fk, s),
            _ => new HookedMeshShader(name, vs, fs, unlit, pf, fk, s),
        };
        sh.AttributeLayout = AttributeLayout.Assign(AttributeLayout.ParseList(_src.Attributes), (int)v);   // [attributes]
        return _color[i] = sh;
    }

    /// <summary>The colour program of a lane for this frame's variant (<see cref="SurfaceFrame"/>; built on first use).</summary>
    internal MeshShader Static(MaterialShading s, int frameKey) => Color(s, SurfaceVariant.Static, frameKey);
    internal InstancedMeshShader Instanced(MaterialShading s, int frameKey) => (InstancedMeshShader)Color(s, SurfaceVariant.Instanced, frameKey);
    internal SkinnedMeshShader Skinned(MaterialShading s, int frameKey) => (SkinnedMeshShader)Color(s, SurfaceVariant.Skinned, frameKey);

    /// <summary>[perf] Camera cutout depth pre-pass program: exact same camera vertex stage as <see cref="Color"/>
    /// (<c>shadow: false</c>, guaranteeing bit-identical <c>gl_Position</c> for <c>DepthFunc.Equal</c>), paired with the
    /// minimal alpha-test depth fragment stage (no lighting, CSM, normal/ORM maps, IBL or fog).</summary>
    internal MeshShader DepthPrepass(MaterialShading s, SurfaceVariant v)
    {
        int i = (int)s * 3 + (int)v;
        if (_prepass[i] is { } p)
            return p;
        bool phys = SurfaceGlsl.IsPhysical(s);
        string vs = phys ? SurfaceGlsl.PhysicalVertex(v, _src, _features, _defines, shadow: false) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedVertex(v, _src, shadow: false), _defines);
        string fs = phys ? SurfaceGlsl.PhysicalDepthFragment(s, _features, _defines, _hasHook ? _src : null, shadow: false) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedDepthFragment(s, _src, shadow: false), _defines);
        string name = ProgramName(s, v, false) + "_prepass";
        int pf = phys ? _features : -1;
        MeshShader sh = v switch
        {
            SurfaceVariant.Instanced => new HookedInstancedShader(name, vs, fs, unlit: true, pf, 0, s),
            SurfaceVariant.Skinned => new HookedSkinnedShader(name, vs, fs, unlit: true, pf, 0, s),
            _ => new HookedMeshShader(name, vs, fs, unlit: true, pf, 0, s),
        };
        sh.AttributeLayout = AttributeLayout.Assign(AttributeLayout.ParseList(_src.Attributes), (int)v);
        return _prepass[i] = sh;
    }

    /// <summary>[perf] Skip custom shadow-variant shaders for non-cutting hooks whose vertex stage never modifies
    /// <c>pos</c>, <c>world</c>, or <c>gl_Position</c> (they cast identical shadows via <c>depth_only_solid</c> / <c>depth_inst_solid</c>).</summary>
    internal static bool SkipNonDisplacingShadow = Environment.GetEnvironmentVariable("BDV_SHADOW_HOOK_SKIP") != "0";
    internal static bool? SkipNonDisplacingShadowAB;
    private bool ShadowNeedsHookVertex(bool cutout) =>
        (SkipNonDisplacingShadowAB ?? SkipNonDisplacingShadow)
            ? (_src.VertexDisplaces || (cutout && _src.VertexWritesUv))
            : _src.HasVertexCode;

    /// <summary>Shadow-pass program, or null when the hook changes nothing the shadow map sees (no vertex
    /// displacement, no fragment code that can cut this material, no alpha hash) — the built-in depth shaders are then exact and
    /// cheaper. <paramref name="cutout"/>: the material alpha-tests, so fragment code writing <c>alpha</c> can cut.</summary>
    internal ShadowVariantShader? Shadow(MaterialShading s, SurfaceVariant v, bool cutout)
    {
        bool phys = SurfaceGlsl.IsPhysical(s);
        bool hash = phys && (_features & PhysFeature.AlphaHash) != 0;
        bool cuts = _src.Discards || (cutout && _src.WritesAlpha) || hash;
        if (!ShadowNeedsHookVertex(cutout) && !cuts)
            return null;
        var arr = cuts ? _shadowCut : _shadowVert;
        int i = (int)s * 3 + (int)v;
        if (arr[i] is { } d)
            return d;
        string vs = phys ? SurfaceGlsl.PhysicalVertex(v, _src, _features, _defines, shadow: true) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedVertex(v, _src, shadow: true), _defines);
        string fs = cuts ? (phys ? SurfaceGlsl.PhysicalDepthFragment(s, _features, _defines, _hasHook ? _src : null) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedDepthFragment(s, _src), _defines))
                         : DepthShader.Frag;
        var shadow = new ShadowVariantShader(ProgramName(s, v, true) + (cuts ? "_cut" : ""), vs, fs, v, fullMaterial: cuts) { PhysFeatures = phys && cuts ? _features : -1 };
        shadow.AttributeLayout = AttributeLayout.Assign(AttributeLayout.ParseList(_src.Attributes), (int)v);   // [attributes]
        return arr[i] = shadow;
    }

    // ── [wyrdmark-gpuinst] GPU-instance twins (InstancePool draws: per-instance data fetched from the pool's records) ──
    private Dictionary<(MaterialShading s, int fk, string layout, bool dither), InstancedMeshShader>? _gi;
    private Dictionary<(MaterialShading s, string layout, bool dither), InstancedMeshShader>? _giPrepass;   // [perf]
    private Dictionary<(MaterialShading s, bool cutout, string layout), ShadowVariantShader?>? _giShadow;

    /// <summary>[wyrdmark-gpuinst] The GPU-instance twin of <see cref="Instanced"/> for a pool's record layout.</summary>
    private Dictionary<string, GpuInstLayout>? _giLayouts;   // [wyrdmark-perf-render] (PrepareSwitch rebuilds the twins)
    internal InstancedMeshShader GpuInstanced(MaterialShading s, int frameKey, GpuInstLayout lay, bool dither)
    {
        int fk = SurfaceFrame.For(s, frameKey);
        var key = (s, fk, lay.Key, dither);
        _gi ??= new();
        (_giLayouts ??= new())[lay.Key] = lay;
        if (_gi.TryGetValue(key, out var p))
            return p;
        const SurfaceVariant v = SurfaceVariant.Instanced;
        bool phys = SurfaceGlsl.IsPhysical(s);
        string vs = phys ? SurfaceGlsl.PhysicalVertex(v, _src, _features, _defines, shadow: false) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedVertex(v, _src, shadow: false), _defines);
        string fs = phys ? SurfaceGlsl.PhysicalFragment(s, _features, _defines, _hasHook ? _src : null, fk) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedFragment(s, _src, fk), _defines);
        vs = GpuInstGlsl.Vertex(vs, lay);
        fs = GpuInstGlsl.Fragment(fs, dither);
        var sh = new HookedInstancedShader("gi_" + ProgramName(s, v, false) + "_" + lay.Key + (dither ? "_d" : ""), vs, fs, s == MaterialShading.Unlit, phys ? _features : -1, fk, s);
        sh.AttributeLayout = GpuInstGlsl.Layout(AttributeLayout.Assign(AttributeLayout.ParseList(_src.Attributes), (int)v), lay);
        return _gi[key] = sh;
    }

    /// <summary>[perf] The GPU-instance twin of <see cref="DepthPrepass"/> for a pool's record layout.</summary>
    internal InstancedMeshShader GpuInstDepthPrepass(MaterialShading s, GpuInstLayout lay, bool dither)
    {
        var key = (s, lay.Key, dither);
        _giPrepass ??= new();
        if (_giPrepass.TryGetValue(key, out var p))
            return p;
        const SurfaceVariant v = SurfaceVariant.Instanced;
        bool phys = SurfaceGlsl.IsPhysical(s);
        string vs = phys ? SurfaceGlsl.PhysicalVertex(v, _src, _features, _defines, shadow: false) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedVertex(v, _src, shadow: false), _defines);
        string fs = phys ? SurfaceGlsl.PhysicalDepthFragment(s, _features, _defines, _hasHook ? _src : null, shadow: false) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedDepthFragment(s, _src, shadow: false), _defines);
        vs = GpuInstGlsl.Vertex(vs, lay);
        fs = GpuInstGlsl.Fragment(fs, dither);
        var sh = new HookedInstancedShader("gi_" + ProgramName(s, v, false) + "_prepass_" + lay.Key + (dither ? "_d" : ""), vs, fs, unlit: true, phys ? _features : -1, 0, s);
        sh.AttributeLayout = GpuInstGlsl.Layout(AttributeLayout.Assign(AttributeLayout.ParseList(_src.Attributes), (int)v), lay);
        return _giPrepass[key] = sh;
    }

    /// <summary>[wyrdmark-gpuinst] The GPU-instance twin of <see cref="Shadow"/> (null when the built-in depth twin is exact).</summary>
    internal ShadowVariantShader? GpuInstShadow(MaterialShading s, bool cutout, GpuInstLayout lay)
    {
        bool skip = SkipNonDisplacingShadowAB ?? SkipNonDisplacingShadow;
        bool phys = SurfaceGlsl.IsPhysical(s);
        bool hash = phys && (_features & PhysFeature.AlphaHash) != 0;
        bool cuts = _src.Discards || (cutout && _src.WritesAlpha) || hash;
        if (!(skip ? (_src.VertexDisplaces || (cutout && _src.VertexWritesUv)) : _src.HasVertexCode) && !cuts)
            return null;
        _giShadow ??= new();
        var key = (s, cutout, lay.Key);
        if (_giShadow.TryGetValue(key, out var d))
            return d;
        const SurfaceVariant v = SurfaceVariant.Instanced;
        string vs = phys ? SurfaceGlsl.PhysicalVertex(v, _src, _features, _defines, shadow: true) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedVertex(v, _src, shadow: true), _defines);
        string fs = cuts ? (phys ? SurfaceGlsl.PhysicalDepthFragment(s, _features, _defines, _hasHook ? _src : null) : SurfaceGlsl.WithDefines(SurfaceGlsl.HookedDepthFragment(s, _src), _defines))
                         : DepthShader.Frag;
        vs = GpuInstGlsl.Vertex(vs, lay);
        fs = GpuInstGlsl.Fragment(fs, dither: false);
        var shadow = new ShadowVariantShader("gi_" + ProgramName(s, v, true) + (cuts ? "_cut_" : "_") + lay.Key, vs, fs, v, fullMaterial: cuts) { PhysFeatures = phys && cuts ? _features : -1 };
        shadow.AttributeLayout = GpuInstGlsl.Layout(AttributeLayout.Assign(AttributeLayout.ParseList(_src.Attributes), (int)v), lay);
        return _giShadow[key] = shadow;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        foreach (var c in _color)
            c?.Dispose();
        foreach (var p in _prepass)
            p?.Dispose();
        foreach (var d in _shadowCut)
            d?.Dispose();
        foreach (var d in _shadowVert)
            d?.Dispose();
        if (_gi != null)
        foreach (var c in _gi.Values)
            c.Dispose();   // [wyrdmark-gpuinst]
        if (_giPrepass != null)
        foreach (var c in _giPrepass.Values)
            c.Dispose();
        if (_giShadow != null)
        foreach (var c in _giShadow.Values)
            c?.Dispose();
    }
}

/// <summary>Shared plumbing of every hooked / custom-variant program.</summary>
internal static class HookShaderCommon
{
    /// <summary>[integration] Before <c>Load</c>: tag a surface program with its frame variant and tell the budget check
    /// which of its samplers are the frame's (<see cref="SurfaceFrame.IsFrameSampler"/>), so an over-budget report names
    /// the material's textures versus the frame's.</summary>
    internal static void Prepare(Shader s, int frameKey, MaterialShading shading)
    {
        s.VariantTag = SurfaceFrame.Tag(frameKey);
        SurfaceFrame.Created(frameKey);
    }

    /// <summary>Frame uniforms a hook (or a custom-shader variant) can read beyond the surface frame.</summary>
    internal static void SetHookFrame(Shader s, in FrameParams f)
    {
        s.SetUniform("u_time", GlslMeshShader.Time);
        s.SetUniform("u_cameraPos", f.ViewPos);
        s.SetUniform("u_viewPos", f.ViewPos);
    }

    /// <summary>Re-throw a compile/link error with the offending generated lines, so a typo in a hook
    /// points at hook code rather than at line 214 of a source nobody wrote.</summary>
    internal static Exception Annotate(Exception e, string name, string vs, string fs)
    {
        var msg = e.Message;
        string src = msg.Contains("VertexShader", StringComparison.Ordinal) ? vs : fs;
        var lines = src.Split('\n');
        var sb = new StringBuilder(msg);
        foreach (Match mm in Regex.Matches(msg, @"0:(\d+):"))
        {
            int ln = int.Parse(mm.Groups[1].Value);
            sb.Append($"\n  --- {name} line {ln} ---");
            for (int i = Math.Max(1, ln - 2); i <= Math.Min(lines.Length, ln + 2); i++)
                sb.Append($"\n  {(i == ln ? ">" : " ")}{i,4}: {lines[i - 1]}");
            if (sb.Length > 6000)
                break;
        }
        return new InvalidOperationException(sb.ToString(), e);
    }
}

/// <summary>Hooked surface program, one draw per object.</summary>
internal sealed class HookedMeshShader : MeshShader
{
    private readonly bool _unlit;
    private readonly int _phys;   // [materials] physical feature set, -1 = a legacy model
    private SurfaceGlsl.PhysLocations? _pl;

    public HookedMeshShader(string name, string vs, string fs, bool unlit, int phys = -1, int frameKey = SurfaceFrame.Legacy, MaterialShading shading = MaterialShading.Lit) : base(name)
    {
        _unlit = unlit;
        _phys = phys;
        HookShaderCommon.Prepare(this, frameKey, shading);   // [integration] variant tag + sampler budget (frame vs material)
        try
        {
            Load(vs, fs);
        }
        catch (Exception e) { throw HookShaderCommon.Annotate(e, name, vs, fs); }
    }

    public override void SetFrame(in FrameParams f)
    {
        SetUniform("u_proj", f.Proj);
        SetUniform("u_view", f.View);
        if (_unlit)
        {
            SetUniform("u_hdrOut", f.HdrOut ? 1 : 0);
            SetOutput(f);
        }
        else
            SetSurfaceFrame(f);
        HookShaderCommon.SetHookFrame(this, f);
        if (!_unlit && _phys >= 0)
            SurfaceGlsl.BindPhysicalFrame(this, _pl ??= new SurfaceGlsl.PhysLocations(this), f, _phys);   // [materials]
        ShaderGlobals.Apply(this);
    }

    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
    {
        SurfaceGlsl.BindObject(this, model, normalMatrix);   // [perf] cached locations
        SurfaceGlsl.BindMaterial(this, material);
        if (_phys >= 0)
            SurfaceGlsl.BindPhysicalMaterial(this, material, _pl ??= new SurfaceGlsl.PhysLocations(this), _phys);   // [materials]
        material.ApplyUniforms(this);
    }
}

/// <summary>Hooked surface program for instanced batches (per-instance matrices, per-material uniforms).</summary>
internal sealed class HookedInstancedShader : InstancedMeshShader
{
    private readonly bool _unlit;
    private readonly int _phys;   // [materials]
    private SurfaceGlsl.PhysLocations? _pl;

    public HookedInstancedShader(string name, string vs, string fs, bool unlit, int phys = -1, int frameKey = SurfaceFrame.Legacy, MaterialShading shading = MaterialShading.Lit) : base(name)
    {
        _unlit = unlit;
        _phys = phys;
        HookShaderCommon.Prepare(this, frameKey, shading);   // [integration] variant tag + sampler budget (frame vs material)
        try
        {
            Load(vs, fs);
        }
        catch (Exception e) { throw HookShaderCommon.Annotate(e, name, vs, fs); }
    }

    public override void SetFrame(in FrameParams f)
    {
        SetUniform("u_proj", f.Proj);
        SetUniform("u_view", f.View);
        if (_unlit)
        {
            SetUniform("u_hdrOut", f.HdrOut ? 1 : 0);
            SetOutput(f);
        }
        else
            SetSurfaceFrame(f);
        HookShaderCommon.SetHookFrame(this, f);
        if (!_unlit && _phys >= 0)
            SurfaceGlsl.BindPhysicalFrame(this, _pl ??= new SurfaceGlsl.PhysLocations(this), f, _phys);   // [materials]
        ShaderGlobals.Apply(this);
    }

    public override void SetMaterial(Material material)
    {
        SurfaceGlsl.BindMaterial(this, material);
        if (_phys >= 0)
            SurfaceGlsl.BindPhysicalMaterial(this, material, _pl ??= new SurfaceGlsl.PhysLocations(this), _phys);   // [materials]
        material.ApplyUniforms(this);
    }
}

/// <summary>Hooked surface program for skinned meshes (joint palette bound per draw).</summary>
internal sealed class HookedSkinnedShader : SkinnedMeshShader
{
    private readonly bool _unlit;
    private readonly int _phys;   // [materials]
    private SurfaceGlsl.PhysLocations? _pl;

    public HookedSkinnedShader(string name, string vs, string fs, bool unlit, int phys = -1, int frameKey = SurfaceFrame.Legacy, MaterialShading shading = MaterialShading.Lit) : base(name)
    {
        _unlit = unlit;
        _phys = phys;
        HookShaderCommon.Prepare(this, frameKey, shading);   // [integration] variant tag + sampler budget (frame vs material)
        try
        {
            Load(vs, fs);
        }
        catch (Exception e) { throw HookShaderCommon.Annotate(e, name, vs, fs); }
    }

    public override void SetFrame(in FrameParams f)
    {
        SetUniform("u_proj", f.Proj);
        SetUniform("u_view", f.View);
        if (_unlit)
        {
            SetUniform("u_hdrOut", f.HdrOut ? 1 : 0);
            SetOutput(f);
        }
        else
            SetSurfaceFrame(f);
        HookShaderCommon.SetHookFrame(this, f);
        if (!_unlit && _phys >= 0)
            SurfaceGlsl.BindPhysicalFrame(this, _pl ??= new SurfaceGlsl.PhysLocations(this), f, _phys);   // [materials]
        ShaderGlobals.Apply(this);
    }

    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
    {
        SurfaceGlsl.BindObject(this, model, normalMatrix);   // [perf] cached locations
        SurfaceGlsl.BindMaterial(this, material);
        if (_phys >= 0)
            SurfaceGlsl.BindPhysicalMaterial(this, material, _pl ??= new SurfaceGlsl.PhysLocations(this), _phys);   // [materials]
        material.ApplyUniforms(this);
    }
}

/// <summary>
/// Shadow-pass program that runs a material's own vertex code (a surface hook's Vertex / WorldVertex,
/// or a custom shader's vertex stage) and optionally its cutting fragment code. In this pass
/// <c>u_proj</c> is the sun's view-projection and <c>u_view</c> identity, so the standard
/// <c>u_proj * u_view * world</c> lands in the shadow map unchanged.
/// </summary>
internal sealed class ShadowVariantShader : Shader
{
    public readonly SurfaceVariant Variant;
    private readonly bool _fullMaterial;
    /// <summary>The renderer's shadow-pass counter when frame uniforms were last bound.</summary>
    internal int FrameStamp = int.MinValue;

    public ShadowVariantShader(string name, string vs, string fs, SurfaceVariant variant, bool fullMaterial) : base(name)
    {
        LenientUniforms = true;
        Variant = variant;
        _fullMaterial = fullMaterial;
        try
        {
            Load(vs, fs);
        }
        catch (Exception e) { throw HookShaderCommon.Annotate(e, name, vs, fs); }
    }

    public void SetFrame(in Matrix4x4 lightViewProj, in Matrix4x4 cameraView, Vector3 cameraPos)
    {
        SetUniform("u_proj", lightViewProj);
        SetUniform("u_view", Matrix4x4.Identity);
        SetUniform("u_time", GlslMeshShader.Time);
        SetUniform("u_cameraPos", cameraPos);
        var v = cameraView;
        SetUniform("u_cameraRight", Vector3.Normalize(new Vector3(v.M11, v.M21, v.M31)));
        SetUniform("u_cameraUp", Vector3.Normalize(new Vector3(v.M12, v.M22, v.M32)));
        SetUniform("u_resolution", new Vector2(Gfx.FramebufferWidth, Gfx.FramebufferHeight));
        ShaderGlobals.Apply(this);   // [materials]
        // [integration] depth programs are frame variant 0: no shadow-map samplers to place
    }

    public void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
    {
        SurfaceGlsl.BindObject(this, model, normalMatrix);   // [perf] cached locations
        SetMaterial(material);
    }

    /// <summary>[materials] Physical feature set of a cutting physical shadow program (-1 otherwise).</summary>
    internal int PhysFeatures = -1;
    private SurfaceGlsl.PhysLocations? _pl;

    public void SetMaterial(Material material)
    {
        if (_fullMaterial)
            SurfaceGlsl.BindMaterial(this, material);
        else
            DepthShader.BindCutout(this, material);
        if (PhysFeatures >= 0)
            SurfaceGlsl.BindPhysicalMaterial(this, material, _pl ??= new SurfaceGlsl.PhysLocations(this), PhysFeatures);   // [materials]
        material.ApplyUniforms(this);
    }

    public void SetJoints(Matrix4x4[] palette, int count) => SetUniformArray("u_joints[0]", palette, Math.Min(count, Skin.MaxJoints));
    /// <summary>[materials] This draw's palette in the frame's joint buffer.</summary>
    public void SetJointBase(int jointBase) => JointBuffer.Bind(this, jointBase);
    internal readonly JointPaletteBuffer.Binding JointBuffer = new();
    internal bool UsesJointBuffer => JointBuffer.Present(this);
}

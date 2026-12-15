namespace BdvEngine;

/// <summary>
/// GLSL injected into the engine's own surface shader — the three.js <c>onBeforeCompile</c> equivalent.
/// A hooked material keeps everything the built-in shader does (its <see cref="Material.Shading"/> model,
/// toon bands, sun shadows, fog, hemisphere + ambient cube, env reflections, HDR output, pixel-art
/// outlines) and only edits values at five defined points:
///
/// <code>
/// var lava = Materials.New("lava", color).WithPbr(0, 0.9f)
///     .WithSurfaceHook(new SurfaceHook("lava") {
///         Uniforms = "uniform float u_heat;",                      // both stages (+ pure helper functions)
///         Vertex   = "pos.y += sin(u_time + pos.x) * 0.1;",          // object space, before skin/model/instance
///         Fragment = "emissive += albedo * u_heat * v_color.r;",     // surface inputs before lighting; may discard
///         Final    = "color = mix(color, vec3(1, 0, 0), 0.1);",      // lit HDR colour before fog / output
///     })
///     .Set("u_heat", 1.5f);
/// </code>
///
/// <para><b>Vertex</b> (object space, bind pose, before skinning / model / instance transform): read-write
/// <c>vec3 pos</c>, <c>vec3 normal</c>, <c>vec2 uv</c>, <c>vec4 vcolor</c>; read <c>a_pos a_normal a_uv
/// a_color</c>, <c>u_model</c> (per instance in instanced batches), <c>u_time</c>, <c>u_cameraPos</c>; write
/// your own <see cref="Varyings"/>.</para>
/// <para><b>WorldVertex</b> (after the transform): read-write <c>vec4 world</c> (w = 1) and
/// <c>vec3 worldNormal</c>.</para>
/// <para><b>Fragment</b> (after every map is sampled, before lighting): read-write <c>vec3 albedo</c>,
/// <c>float alpha</c>, <c>vec3 emissive</c>, <c>vec3 N</c> (world, normal-mapped, facing the viewer),
/// <c>float rough</c>, <c>float metal</c>, <c>float ao</c>; read <c>vec3 V</c> (to the camera),
/// <c>vec2 uv</c> (transformed), <c>vec4 base</c> (texture × colour × vertex colour), <c>v_worldPos</c>
/// (= <c>v_fragPos</c>), <c>v_objPos</c> (object-space bind-pose position), <c>v_normal v_uv v_color</c>,
/// <c>u_time u_cameraPos u_view</c>, <c>gl_FrontFacing</c>. <c>discard</c> is allowed; the material's
/// <see cref="Material.AlphaCutoff"/> (cutout) is applied to <c>alpha</c> after the hook.</para>
/// <para><b>Final</b>: read-write <c>vec3 color</c> (linear HDR, emissive included, before fog and
/// output encoding) and <c>alpha</c>; the light-loop results stay readable — PBR: <c>Lo</c> (direct light);
/// Lit: <c>lit</c> (ambient + diffuse irradiance) and <c>specAcc</c>; plus everything Fragment sees.</para>
///
/// <para><b>Shadows.</b> The shadow pass runs <see cref="Vertex"/> / <see cref="WorldVertex"/>, and runs
/// <see cref="Fragment"/> when it can cut (its code contains <c>discard</c>, or <c>alpha</c> on a cutout material) — so swaying
/// foliage casts a swaying shadow and a cut-away wall a cut shadow. In that pass <c>u_view</c> is identity;
/// opt out per material with <see cref="Material.ShadowUsesShader"/>.</para>
///
/// <para><b>Uniforms:</b> per material with <see cref="Material.Set(string, float)"/>; shared by every material
/// carrying this hook object with <see cref="Set(string, float)"/> (a material's own value wins). Set every
/// uniform the hook declares — programs are shared and GL keeps the last value. Chain hooks with
/// <see cref="Compose"/>.</para>
///
/// <para><b>Programs</b> are cached by <see cref="Key"/> + source: hooks with the same key and source share
/// one program per (shading, static / instanced / skinned) variant, so hooked materials still instance by
/// (mesh, material). Changing any source property invalidates the hook's programs; they recompile on next
/// use. Uniforms set with <see cref="Material.Set(string, float)"/> reach every variant, the shadow pass
/// included. Materials without a hook are untouched: same programs, same cost.</para>
/// </summary>
public sealed class SurfaceHook
{
    private string? _uniforms, _varyings, _vertexHelpers, _vertex, _worldVertex, _fragmentHelpers, _fragment, _final;
    private string? _attributes;   // [attributes]
    private string? _light, _fog, _clip;   // [materials] per-light, fog and clip-space points

    public SurfaceHook(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("SurfaceHook needs a key (it names and caches its programs).", nameof(key));
        Key = key;
    }

    /// <summary>Names the hook's programs and keys the program cache (like three's
    /// <c>customProgramCacheKey</c>). Hooks with equal keys AND equal source share programs.</summary>
    public string Key
    {
        get;
    }

    /// <summary>Declarations visible in BOTH stages: uniforms, constants, pure helper functions.</summary>
    public string? Uniforms
    {
        get => _uniforms; set => Set(ref _uniforms, value);
    }

    /// <summary>Extra varyings, declared without a storage qualifier: <c>"float v_glow; vec3 v_seed;"</c>. Written in
    /// <see cref="Vertex"/>, read in <see cref="Fragment"/> / <see cref="Final"/>. An interpolation qualifier may lead a
    /// declaration (<c>"flat float v_kind;"</c>, also <c>noperspective</c> / <c>smooth</c>): it is emitted on both sides
    /// before <c>out</c> / <c>in</c>, as GLSL requires. // [malleus-fauna]</summary>
    public string? Varyings
    {
        get => _varyings; set => Set(ref _varyings, value);
    }

    /// <summary>[attributes] Custom vertex attributes the hook reads in <see cref="Vertex"/>, declared without a qualifier:
    /// <c>"float aPhase; vec4 aSeed;"</c>. They come from the mesh (<see cref="Mesh.SetAttribute"/>, per vertex or per
    /// instance) or an <see cref="InstancedMeshComponent"/>; missing ones read 0 (w = 1). Pass them on to
    /// <see cref="Fragment"/> through <see cref="Varyings"/>. At most 4 on instanced meshes (see <see cref="AttributeLayout"/>).</summary>
    public string? Attributes
    {
        get => _attributes; set => Set(ref _attributes, value);
    }

    /// <summary>Vertex-stage-only functions (may read <c>u_model</c>, attributes); called from
    /// <see cref="Vertex"/> / <see cref="WorldVertex"/>.</summary>
    public string? VertexHelpers
    {
        get => _vertexHelpers; set => Set(ref _vertexHelpers, value);
    }

    /// <summary>Object-space vertex code (see the class summary for the variables).</summary>
    public string? Vertex
    {
        get => _vertex; set => Set(ref _vertex, value);
    }

    /// <summary>World-space vertex code, after the model / skin / instance transform: edit <c>world</c> and
    /// <c>worldNormal</c>.</summary>
    public string? WorldVertex
    {
        get => _worldVertex; set => Set(ref _worldVertex, value);
    }

    /// <summary>Fragment-stage-only functions; they may call the engine's lighting helpers
    /// (<c>lightAt</c>, <c>attenuation</c>, <c>ambientAt</c>, <c>sunVisibility</c>, <c>toonNL</c>,
    /// <c>applyFog</c>) — except in Unlit materials, which have none of them.</summary>
    public string? FragmentHelpers
    {
        get => _fragmentHelpers; set => Set(ref _fragmentHelpers, value);
    }

    /// <summary>Surface code before lighting (see the class summary). May <c>discard</c>.</summary>
    public string? Fragment
    {
        get => _fragment; set => Set(ref _fragment, value);
    }

    /// <summary>Code on the lit colour before fog and output (see the class summary).</summary>
    public string? Final
    {
        get => _final; set => Set(ref _final, value);
    }

    /// <summary>[materials] Code run once per light inside the light loop of the physical / Lambert models, after the
    /// engine's own BRDF for that light: read <c>i</c> (light index), <c>L</c> (unit vector to the light), <c>radiance</c>
    /// (colour × intensity × distance / cone attenuation × shadow), <c>NoL</c> (= dot(N, L), may be negative: back-lit
    /// translucency), <c>N V albedo diffuseColor</c> and every surface variable; add to <c>diffuseLight</c> /
    /// <c>specularLight</c> (direct accumulators, linear). Wrap lighting, subsurface, leaf translucency, rim per light.</summary>
    public string? Light
    {
        get => _light; set => Set(ref _light, value);
    }

    /// <summary>[materials] Replaces the fog of this material's programs: the body of
    /// <c>vec3 applyFog(vec3 color, vec3 fragPos, vec3 viewPos)</c> (world positions), returning the fogged colour; the
    /// engine's fog stays callable as <c>engineFog(color, fragPos, viewPos)</c> and its uniforms (<c>u_fogDensity</c>,
    /// <c>u_fogColor</c>, <c>u_fogOn</c>) readable. Null = <see cref="ShaderGlobals.Fog"/> (the scene-wide fog hook) or the engine's.</summary>
    public string? Fog
    {
        get => _fog; set => Set(ref _fog, value);
    }

    /// <summary>[materials] Clip-space vertex code after the transform: read-write <c>gl_Position</c>, read <c>world</c>,
    /// <c>worldNormal</c>, <c>u_view</c>, <c>u_proj</c> — depth tweaks, view-space offsets (decals pulled toward the camera,
    /// first-person shells). Runs in the shadow pass too (there <c>u_proj</c> is the light's view-projection).</summary>
    public string? Clip
    {
        get => _clip; set => Set(ref _clip, value);
    }

    /// <summary>Bumped by every source change; programs built for an older version are discarded.</summary>
    public int Version
    {
        get; private set;
    }

    /// <summary>True when the hook moves vertices (the shadow pass needs its own vertex stage).</summary>
    internal bool HasVertexCode => !string.IsNullOrWhiteSpace(_vertex) || !string.IsNullOrWhiteSpace(_worldVertex) || !string.IsNullOrWhiteSpace(_clip);

    // [perf] Conservative static analysis: true unless Vertex / WorldVertex definitely cannot modify pos / world / gl_Position.
    // Hooks whose vertex stage only computes fragment varyings (e.g., world-normal / local-pos passthroughs) can cast solid
    // shadows through the built-in depth_only_solid / depth_inst_solid programs with zero visual change.
    private static readonly System.Text.RegularExpressions.Regex RxComments =
        new(@"//[^\n]*|/\*[\s\S]*?\*/", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex RxWritePos =
        new(@"\bpos(?:\s*\.\s*[xyzwrgba]+|\s*\[[^\]]+\])*\s*(?:[+\-*/%&|^]?=(?!=)|\+\+|--)|(?:\+\+|--)\s*pos\b|\bbdvApplyMorphs\b|\bgl_Position\b", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex RxWriteWorld =
        new(@"\bworld(?:\s*\.\s*[xyzwrgba]+|\s*\[[^\]]+\])*\s*(?:[+\-*/%&|^]?=(?!=)|\+\+|--)|(?:\+\+|--)\s*world\b|\bgl_Position\b", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex RxWriteUv =
        new(@"\buv(?:\s*\.\s*[xyzwrgba]+|\s*\[[^\]]+\])*\s*(?:[+\-*/%&|^]?=(?!=)|\+\+|--)|(?:\+\+|--)\s*uv\b", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex RxOutParam =
        new(@"\b(?:in)?out\b", System.Text.RegularExpressions.RegexOptions.Compiled);

    private bool? _vertexDisplaces, _vertexWritesUv;

    internal bool VertexDisplaces => _vertexDisplaces ??= ComputeVertexDisplaces();
    internal bool VertexWritesUv => _vertexWritesUv ??= ComputeVertexWritesUv();

    private bool HasOutHelper()
    {
        if (!string.IsNullOrWhiteSpace(_vertexHelpers) && RxOutParam.IsMatch(RxComments.Replace(_vertexHelpers, "")))
            return true;
        if (!string.IsNullOrWhiteSpace(_uniforms) && RxOutParam.IsMatch(RxComments.Replace(_uniforms, "")))
            return true;
        return false;
    }

    private bool ComputeVertexDisplaces()
    {
        if (!string.IsNullOrWhiteSpace(_clip))
            return true;
        bool hasV = !string.IsNullOrWhiteSpace(_vertex), hasW = !string.IsNullOrWhiteSpace(_worldVertex);
        if (!hasV && !hasW)
            return false;
        if (HasOutHelper())
            return true;
        if (hasV && RxWritePos.IsMatch(RxComments.Replace(_vertex!, "")))
            return true;
        if (hasW && RxWriteWorld.IsMatch(RxComments.Replace(_worldVertex!, "")))
            return true;
        return false;
    }

    private bool ComputeVertexWritesUv()
    {
        if (string.IsNullOrWhiteSpace(_vertex))
            return false;
        if (HasOutHelper())
            return true;
        return RxWriteUv.IsMatch(RxComments.Replace(_vertex, ""));
    }

    /// <summary><see cref="Fragment"/> can discard: the shadow pass must run it.</summary>
    internal bool Discards => _fragment != null && _fragment.Contains("discard", StringComparison.Ordinal);
    /// <summary><see cref="Fragment"/> touches alpha: the shadow pass must run it for cutout materials.</summary>
    internal bool WritesAlpha => _fragment != null && _fragment.Contains("alpha", StringComparison.Ordinal);

    /// <summary>Everything that ends up in the GLSL — the cache key next to <see cref="Key"/>.</summary>
    internal string Fingerprint => _fingerprint ??= string.Join("\u0001", _uniforms, _varyings, _vertexHelpers, _vertex, _worldVertex, _fragmentHelpers, _fragment, _final)
                                                   + (_attributes == null ? "" : "\u0001" + _attributes)   // [attributes]
                                                   + (_light == null && _fog == null && _clip == null ? "" : "\u0002" + _light + "\u0001" + _fog + "\u0001" + _clip);   // [materials]
    private string? _fingerprint;

    private void Set(ref string? field, string? value)
    {
        if (field == value)
            return;
        string? old = _compiled ? Fingerprint : null;   // computed from the OLD source
        field = value;
        _fingerprint = null;
        _vertexDisplaces = null;
        _vertexWritesUv = null;
        Version++;
        if (old != null)
        {
            _compiled = false;
            SurfaceHookPrograms.Release(Key, old);
        }
    }

    /// <summary>Set once programs were built from this hook (so a later edit releases them).</summary>
    internal bool _compiled;

    /// <summary>
    /// Chain several hooks into one (three.js: an onBeforeCompile that calls the previous one). Declarations are
    /// concatenated in order; each code section runs every part in its own <c>{ }</c> scope, in order, so locals
    /// don't collide. Uniform names must not clash between the parts. Shared uniforms
    /// (<see cref="Set(string, float)"/>) are not inherited — set them on the composite.
    /// </summary>
    public static SurfaceHook Compose(string key, params SurfaceHook[] hooks)
    {
        static string? Decl(IEnumerable<string?> parts)
        {
            var list = parts.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            return list.Count == 0 ? null : string.Join("\n", list);
        }
        static string? Code(IEnumerable<string?> parts)
        {
            var list = parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => "    {\n" + p + "\n    }").ToList();
            return list.Count == 0 ? null : string.Join("\n", list);
        }
        // [malleus-providence] varyings / attributes are declaration LISTS that may end without a ';' ("vec3 a; vec2 b"):
        // joined as they were, the next part's first declaration ran into the last one ("vec2 b\nfloat c;" — a syntax
        // error on both backends). Each part is terminated before joining.
        static string? List(IEnumerable<string?> parts) => Decl(parts.Select(p => string.IsNullOrWhiteSpace(p) ? p : p.TrimEnd().EndsWith(';') ? p : p.TrimEnd() + ";"));
        return new SurfaceHook(key)
        {
            Uniforms = Decl(hooks.Select(h => h.Uniforms)),
            Varyings = List(hooks.Select(h => h.Varyings)),
            Attributes = List(hooks.Select(h => h.Attributes)),   // [attributes]
            VertexHelpers = Decl(hooks.Select(h => h.VertexHelpers)),
            FragmentHelpers = Decl(hooks.Select(h => h.FragmentHelpers)),
            Vertex = Code(hooks.Select(h => h.Vertex)),
            WorldVertex = Code(hooks.Select(h => h.WorldVertex)),
            Fragment = Code(hooks.Select(h => h.Fragment)),
            Final = Code(hooks.Select(h => h.Final)),
            Light = Code(hooks.Select(h => h.Light)),   // [materials]
            Clip = Code(hooks.Select(h => h.Clip)),
            Fog = hooks.Select(h => h.Fog).LastOrDefault(f => !string.IsNullOrWhiteSpace(f)),   // one fog: the last part's
        };
    }

    // ── shared uniforms (three.js shared uniform objects) ──────────────────────────────────

    /// <summary>Uniform values shared by every material carrying THIS hook object — a global clock or wind
    /// strength set once per frame instead of once per material. Applied before each material's own
    /// <see cref="Material.Set(string, float)"/> values (which win on a name clash), in every variant and
    /// the shadow pass. Never allocates.</summary>
    public SurfaceHook Set(string uniform, float v)
    {
        SharedUniforms.Set(uniform, v);
        return this;
    }
    public SurfaceHook Set(string uniform, int v)
    {
        SharedUniforms.Set(uniform, v);
        return this;
    }
    public SurfaceHook Set(string uniform, System.Numerics.Vector2 v)
    {
        SharedUniforms.Set(uniform, v);
        return this;
    }
    public SurfaceHook Set(string uniform, System.Numerics.Vector3 v)
    {
        SharedUniforms.Set(uniform, v);
        return this;
    }
    public SurfaceHook Set(string uniform, System.Numerics.Vector4 v)
    {
        SharedUniforms.Set(uniform, v);
        return this;
    }
    public SurfaceHook Set(string uniform, Texture t)
    {
        SharedUniforms.Set(uniform, t);
        return this;
    }
    /// <summary>[malleus-environment] A shared vec4 uniform array (edited in place by the caller, uploaded per draw).</summary>
    public SurfaceHook Set(string uniform, System.Numerics.Vector4[] values, int count = -1)
    {
        SharedUniforms.Set(uniform, values, count);
        return this;
    }

    internal readonly UniformBlock SharedUniforms = new();

    /// <summary>Live program sets in the cache (one per distinct key + source) — diagnostics and gates.</summary>
    public static int CachedProgramSets => SurfaceHookPrograms.CachedSources;

    public override string ToString() => $"SurfaceHook({Key})";
}

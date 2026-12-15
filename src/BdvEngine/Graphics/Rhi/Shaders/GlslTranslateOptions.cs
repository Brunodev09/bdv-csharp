namespace BdvEngine.Rhi.Shaders;

/// <summary>[webgpu] Knobs of <see cref="GlslTranslator.Translate"/>. Every default is the engine's convention.</summary>
public sealed class GlslTranslateOptions
{
    public static readonly GlslTranslateOptions Default = new();

    /// <summary>Which generated block a loose uniform lands in. null = <see cref="UniformClassifier.Default"/>.
    /// Also asked for user-declared block names (their <see cref="UniformBlockLayout.Frequency"/>).</summary>
    public Func<string, UniformFrequency>? Classify;

    /// <summary>Override of the texture binding's sample kind: (GL sampler name, GLSL type) → kind, or null to use the
    /// heuristics (<c>*Shadow</c> → Depth + comparison; <c>isampler</c> → Sint; <c>usampler</c> → Uint; a plain sampler whose
    /// name contains "shadow" or "depth" → UnfilterableFloat; else Float). For an array the name is the element's (<c>m[0]</c>).
    /// <see cref="TextureSampleKind.Depth"/> is only valid for <c>*Shadow</c> samplers (a depth texture sampled by a plain
    /// sampler must be UnfilterableFloat); returning it for another sampler is downgraded with a warning.</summary>
    public Func<string, string, TextureSampleKind?>? TextureKind;

    /// <summary>Vertex epilogue <c>gl_Position.y = -gl_Position.y</c> (the GL-in-memory convention). Default true.</summary>
    public bool FlipY = true;

    /// <summary>Vertex epilogue <c>gl_Position.z = (gl_Position.z + gl_Position.w) * 0.5</c> (GL [-1,1] clip depth → [0,1]).</summary>
    public bool RemapDepth = true;

    /// <summary>Compile the Vulkan flavour with shaderc into <see cref="TranslatedProgram.SpirvVertex"/> / <c>SpirvFragment</c>.</summary>
    public bool CompileSpirv = true;

    /// <summary>shaderc optimisation (Performance) for the SPIR-V; false = Zero. [wave 2] Default <b>off</b>
    /// (<c>BDV_SHADERC_O=1</c> turns it on): with -O, glslang's SSA form reaches naga's SPIR-V front end as loop-header
    /// OpPhis, and naga 29 mis-orders the copies of two loop-carried values — <c>for (...) { s += a * n(p); a *= 0.5; }</c>
    /// read the already-halved <c>a</c> (fbm noise in every game: 37 % of a test quad's pixels off by up to 65). At -O0
    /// the variables stay in function memory and the result is GL's. Metal's compiler optimises the MSL either way (a
    /// full-screen PBR pass at 3840×2160: the same frame time), and translation is 3–5× faster.</summary>
    public bool Optimize = Environment.GetEnvironmentVariable("BDV_SHADERC_O") == "1";

    /// <summary>[added] <c>textureSize/texelFetch/texelFetchOffset/textureQueryLevels/textureSamples</c> on a split sampler
    /// take the texture alone (<c>GL_EXT_samplerless_texture_functions</c>) instead of <c>sampler2D(t, s)</c>. Default true
    /// (naga's SPIR-V front end rejects OpImage on a sampled image).</summary>
    public bool SamplerlessQueries = true;

    /// <summary>[added] How functions taking sampler parameters (three's <c>getShadow(sampler2D shadowMap, ...)</c>) are
    /// translated. Default <see cref="SamplerParamMode.Specialize"/> (the only mode that needs neither inlining nor naga
    /// support for textures passed through function arguments).</summary>
    public SamplerParamMode SamplerParams = SamplerParamMode.Specialize;

    /// <summary>[webgpu] naga std140 workaround: arrays whose element is under 16 bytes (<c>float/int/uint/bool/vec2[N]</c>)
    /// are declared <c>vec4[N]</c> in the Vulkan flavour and read <c>name[i].x</c> / <c>.xy</c> (naga 0.19 ignored their
    /// ArrayStride and read them packed, silently). Same bytes either way: offsets and the GL flavour never change.
    /// Disable for experiments with <c>BDV_NAGA_STD140_OFF=arrays</c>. docs/WEBGPU.md §3 (naga table): naga 29 still needs it.</summary>
    public bool PadSmallArrays = !NagaWorkaroundOff("arrays");

    /// <summary>[webgpu] naga std140 workaround: uniform structs get trailing <c>_bdvPad</c> floats up to a multiple of 16 bytes
    /// (naga 0.19 sized them by their members, so arrays of them had the wrong stride). <c>BDV_NAGA_STD140_OFF=structs</c>.</summary>
    public bool PadUniformStructs = !NagaWorkaroundOff("structs");

    /// <summary>[webgpu] naga std140 workaround: a loose <c>matCx2</c> uniform becomes <c>vec4 name_bdvM[C]</c> (std140's
    /// 16-byte column stride). naga rejects that stride outright ("unsupported matrix stride 16 for a 2x2 matrix", 0.19 and
    /// 29 alike), so this one stays. <c>BDV_NAGA_STD140_OFF=mat2</c>.</summary>
    public bool TwoRowMatricesAsVec4 = !NagaWorkaroundOff("mat2");

    private static bool NagaWorkaroundOff(string which)
        => (Environment.GetEnvironmentVariable("BDV_NAGA_STD140_OFF") ?? "").Split(',', StringSplitOptions.TrimEntries).Contains(which);

    /// <summary>[wave 3 perf] A global <c>const</c> array that is indexed dynamically becomes a uniform array of the frame
    /// block, its initializer the default (both flavours): glslang → SPIR-V → naga copies a dynamically indexed const array
    /// into function memory at every access (terrain splat / palette tables: a main pass 10× the GPU time of GL). Same values.
    /// <c>BDV_CONST_ARRAYS=keep</c> turns it off (A/B).</summary>
    public bool ConstArraysAsUniforms = Environment.GetEnvironmentVariable("BDV_CONST_ARRAYS") != "keep";

    /// <summary>[integration] The engine's frame-wide textures (shadow maps, the environment probe, the BRDF table, the scene
    /// colour — <see cref="GlslTranslator.EngineSamplerClass"/>) are read through two SHARED samplers in the Vulkan flavour
    /// (clamp + nearest for the depth maps, clamp + trilinear for the rest), the way native engines bind static samplers:
    /// textures stay one binding each, but a program's sampler count no longer grows with the frame's features (Metal and
    /// so WebGPU on Apple GPUs allow 16 samplers per stage against 128 textures). Their sampler state is the engine's
    /// (those textures are engine-owned and always use exactly these states). Only with <see cref="CompileSpirv"/> (the
    /// RHI's GL backend keeps one sampler per texture). Default true.</summary>
    public bool SharedEngineSamplers = true;

    /// <summary>[added] VS outputs the fragment stage never reads become private globals in the Vulkan flavour (saves
    /// inter-stage locations, no ShaderUnusedVertexOutput needed). Default true.</summary>
    public bool DropUnusedVaryings = true;

    /// <summary>[added] Disk-cache key for the delegates above: <see cref="GlslProgramCache"/> cannot hash a
    /// <see cref="Classify"/> / <see cref="TextureKind"/> delegate, so options carrying one are cached in memory only (by
    /// delegate identity) unless this is set. Set it to a string that changes whenever the delegates' answers change
    /// (e.g. <c>"mygame-classify-v2"</c>); it replaces the delegates in the cache key.</summary>
    public string? CacheSalt;
}

public enum SamplerParamMode
{
    /// <summary>One copy of the function per distinct global sampler argument (<c>getShadow_directionalShadowMap_0_bdv</c>);
    /// the copy reads the global texture/sampler directly, the call drops the sampler argument.</summary>
    Specialize,
    /// <summary>Split parameters <c>(texture2D t, sampler s)</c>. naga 0.19 only accepts a comparison (shadow) sample through
    /// a function argument after shaderc -O inlined it.</summary>
    Split,
    /// <summary>Keep <c>sampler2D</c> parameters, pass <c>sampler2D(t, s)</c> (glslang rejects: "sampler constructor must appear
    /// at point of use").</summary>
    Combined,
}

/// <summary>[webgpu] Default uniform → block classification (engine + three.js names). Anything not listed is
/// <see cref="UniformFrequency.Material"/>.</summary>
public static class UniformClassifier
{
    private static readonly HashSet<string> FrameNames = new()
    {
        // engine (MeshShader.SetFrame / SetLights / SetShadow / SetSkyFog / SetOutput, SurfaceHook built-ins)
        "u_proj", "u_view", "u_viewPos", "u_cameraPos", "u_ambientColor", "u_ambientGround", "u_hemiAmbient", "u_hasAmbCube",
        "u_ambPX", "u_ambNX", "u_ambPY", "u_ambNY", "u_ambPZ", "u_ambNZ", "u_envSky", "u_envGround", "u_envSpecular",
        "u_envDielectric", "u_orthoViewDir", "u_lightCount", "u_lightViewProj", "u_hdrOut", "u_threeAlpha", "u_time", "u_resolution",
        // three.js (ThreeProgram.BindFrame)
        "projectionMatrix", "viewMatrix", "cameraPosition", "isOrthographic", "toneMappingExposure", "ambientLightColor", "lightProbe",
        "fogColor", "fogNear", "fogFar", "fogDensity", "logDepthBufFC", "cameraNear", "cameraFar",
    };

    private static readonly string[] FramePrefixes =
    {
        "u_light", "u_shadow", "u_fog", "u_sky", "u_sun", "u_toon", "u_out",
        "directionalLights", "pointLights", "spotLights", "hemisphereLights", "rectAreaLights",
        "directionalLightShadows", "pointLightShadows", "spotLightShadows",
        "directionalShadowMatrix", "pointShadowMatrix", "spotLightMatrix", "clippingPlanes",
    };

    private static readonly HashSet<string> ObjectNames = new()
    {
        "u_model", "u_normalMatrix", "u_joints",
        "modelMatrix", "modelViewMatrix", "normalMatrix", "bindMatrix", "bindMatrixInverse",
        "morphTargetInfluences", "morphTargetBaseInfluence",
    };

    public static UniformFrequency Default(string name)
    {
        if (ObjectNames.Contains(name))
            return UniformFrequency.Object;
        if (FrameNames.Contains(name))
            return UniformFrequency.Frame;
        foreach (var p in FramePrefixes)
        if (name.StartsWith(p, StringComparison.Ordinal))
            return UniformFrequency.Frame;
        return UniformFrequency.Material;
    }
}

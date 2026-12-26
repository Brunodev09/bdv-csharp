namespace BdvEngine;

/// <summary>
/// [upscale] Texture detail of a temporally upscaled frame. The GPU picks a texture's mip level for the resolution it
/// draws at, so a world drawn at half the window's resolution gets textures one level too soft for the window. The
/// surface programs therefore sample their maps with <c>bdvTexture(sampler, uv)</c>, which adds <c>log2(render
/// scale)</c> to the level while <see cref="TaaEffect.Upscale"/> runs. In every other game it is <c>texture(sampler,
/// uv)</c>, the same code as before. A <see cref="SurfaceHook"/> or a custom material may call <c>bdvTexture</c> on its
/// own maps.
/// </summary>
internal static class SurfaceDetail
{
    private const string Switch = "BDV_LOD_BIAS";

    internal const string Glsl = @"
#ifdef BDV_LOD_BIAS
uniform float u_lodBias;
#define bdvTexture(map, at) texture(map, at, u_lodBias)
#else
#define bdvTexture(map, at) texture(map, at)
#endif
";

    private static bool _enabled;

    /// <summary>Mip levels added this frame (0 or below).</summary>
    internal static float Bias;

    /// <summary>Surface programs are built with the bias from now on (the first upscaled frame turns it on).</summary>
    internal static void Enable()
    {
        if (_enabled)
            return;
        _enabled = true;
        ShaderGlobals.EngineFeatureChanged(true);
    }

    /// <summary>Turns the bias on in a fragment source that uses it (Shader.Load).</summary>
    internal static string Define(string source) => _enabled ? EngineDefine.Insert(source, Switch) : source;

    internal static void Apply(Shader shader)
    {
        if (_enabled)
            shader.SetUniform("u_lodBias", Bias);
    }
}

/// <summary>Inserts an engine feature's <c>#define</c> into the shaded fragment programs that know it.</summary>
internal static class EngineDefine
{
    internal static string Insert(string source, string name)
    {
        string define = "#define " + name + " 1";
        if (!source.Contains(name, StringComparison.Ordinal) || source.Contains(define, StringComparison.Ordinal))
            return source;
        if (source.Contains("#define SHADOW_PASS", StringComparison.Ordinal))
            return source;
        int versionEnd = source.StartsWith("#version", StringComparison.Ordinal) ? source.IndexOf('\n') : -1;
        return versionEnd < 0
            ? define + "\n" + source
            : source[..(versionEnd + 1)] + define + "\n" + source[(versionEnd + 1)..];
    }
}

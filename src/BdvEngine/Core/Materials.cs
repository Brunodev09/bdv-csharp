namespace BdvEngine;

/// <summary>
/// Convenience material factory — the "standard material" of the unified API. For the slice a
/// Standard material is a flat-shaded colour under the lit shader (built on the existing
/// <see cref="Materials3D"/> white-texture trick). Phase 4 turns this into a real StandardMaterial
/// with textures + metallic/roughness and per-material shader selection, at which point the
/// signatures here grow (a texture overload, etc.) without changing call sites that pass a colour.
/// </summary>
public static class Materials
{
    private static int _auto;

    /// <summary>A Blinn-Phong lit coloured material with an auto-generated name (the default look).</summary>
    public static string Standard(Color color) => Materials3D.Solid($"__std_{_auto++}", color);

    /// <summary>A lit coloured material with an explicit, idempotent name (safe to call repeatedly
    /// from loops that spawn many objects sharing a palette).</summary>
    public static string Standard(string name, Color color) => Materials3D.Solid(name, color);

    /// <summary>An unlit (flat) coloured material — ignores scene lighting.</summary>
    public static string Unlit(Color color)
    {
        var m = Make($"__unlit_{_auto++}", color);
        m.Shading = MaterialShading.Unlit;
        return m.Name;
    }

    /// <summary>A PBR-lite coloured material with metallic/roughness (0..1).</summary>
    public static string Pbr(Color color, float metallic = 0f, float roughness = 0.5f)
    {
        var m = Make($"__pbr_{_auto++}", color);
        m.Shading = MaterialShading.Pbr;
        m.Metallic = metallic;
        m.Roughness = roughness;
        return m.Name;
    }

    /// <summary>A new material OBJECT for fluent configuration — the three.js way:
    /// <c>Materials.New("rock").WithPbr(0, 0.9f).WithMaps(map: albedo, normal: nrm)</c>. Registered under
    /// <paramref name="name"/> (auto-named when null); pass it to <c>World.Add(mesh, material)</c> or
    /// <c>ObjectHandle.Material(material)</c>. Defaults to PBR shading (metal 0, roughness 0.6).</summary>
    public static Material New(string? name = null, Color? color = null)
    {
        name ??= $"__mat_{_auto++}";
        if (MaterialManager.TryPeek(name, out var existing))
            return existing;
        Materials3D.EnsureWhiteTexture();
        var m = new Material(name, Materials3D.WhiteTexture, color ?? Color.White)
        {
            Shading = MaterialShading.Pbr,
            Metallic = 0f,
            Roughness = 0.6f,
        };
        MaterialManager.Register(m);
        return m;
    }

    /// <summary>A custom-GLSL material (three.js ShaderMaterial). See <see cref="GlslMeshShader"/>
    /// for everything the engine provides to your code.</summary>
    public static Material Shader(string name, string fragment, string? vertex = null,
                                  BlendMode blend = BlendMode.Opaque, bool doubleSided = false)
    {
        if (MaterialManager.TryPeek(name, out var existing))
            return existing;
        Materials3D.EnsureWhiteTexture();
        var m = new Material(name, Materials3D.WhiteTexture, Color.White, new GlslMeshShader(name, fragment, vertex))
        {
            Blend = blend,
            DoubleSided = doubleSided,
        };
        m.CastShadows = !m.IsTransparent;
        MaterialManager.Register(m);
        return m;
    }

    // Registers a coloured material (via the shared white texture) and returns the Material so the
    // shading family / PBR params can be set on it.
    private static Material Make(string name, Color color)
    {
        Materials3D.Solid(name, color);
        return MaterialManager.Get(name);
    }
}

using System.Numerics;

namespace BdvEngine;

/// <summary>The three textures a procedural surface uploads as.</summary>
/// <param name="Albedo">Base colour (sRGB).</param>
/// <param name="Normal">Tangent-space normal map (linear, OpenGL/glTF green-up).</param>
/// <param name="Orm">Occlusion / roughness / metalness (linear).</param>
public sealed record SurfaceTextures(Texture Albedo, Texture Normal, Texture Orm);

/// <summary>
/// A complete procedural material as CPU images: albedo, height (→ normal map), roughness, optional
/// metalness and occlusion. Returned by every <see cref="Patterns"/> generator; edit any map before
/// uploading (tint the albedo, scale the roughness, add grime).
/// <code>
/// var bricks = Patterns.Bricks(512, rows: 8, columns: 4, seed: 2);
/// string mat = bricks.CreateMaterial("bricks");                  // albedo + normal + ORM wired
/// w.Add(Geometry.Box(4, 2, 0.3f).WorldUV(1f)).Material(mat);
/// bricks.SavePngs("shots/bricks");                                // _albedo/_normal/_orm/_height.png
/// </code>
/// </summary>
public sealed class SurfaceMaps
{
    public TexturePainter Albedo
    {
        get; set;
    }
    public FloatMap Height
    {
        get; set;
    }
    public FloatMap Roughness
    {
        get; set;
    }
    /// <summary>Null = non-metal everywhere.</summary>
    public FloatMap? Metalness
    {
        get; set;
    }
    /// <summary>Null = derived from <see cref="Height"/> on demand (<see cref="FloatMap.ToOcclusion"/>).</summary>
    public FloatMap? Occlusion
    {
        get; set;
    }
    /// <summary>Relief depth for the normal map, as a fraction of the texture width.</summary>
    public float NormalDepth { get; set; } = 0.02f;

    public SurfaceMaps(TexturePainter albedo, FloatMap height, FloatMap roughness)
    {
        Albedo = albedo;
        Height = height;
        Roughness = roughness;
    }

    public int Size => Albedo.Width;

    /// <summary>Normal map from <see cref="Height"/> at <see cref="NormalDepth"/>.</summary>
    public TexturePainter NormalMap() => Height.ToNormalMap(NormalDepth);

    /// <summary>Packed ORM (R occlusion, G roughness, B metalness).</summary>
    public TexturePainter OrmMap()
        => TextureMaps.PackOrm(Occlusion ?? Height.ToOcclusion(Size / 64f), Roughness, Metalness);

    /// <summary>Upload (or update) <c>name</c> (albedo, sRGB), <c>name_n</c> (normal) and
    /// <c>name_orm</c>. Needs the GL context.</summary>
    public SurfaceTextures ToTextures(string name)
        => new(Albedo.ToTexture(name, TextureOptions.Color),
               NormalMap().ToTexture(name + "_n", TextureOptions.Data),
               OrmMap().ToTexture(name + "_orm", TextureOptions.Data));

    /// <summary>
    /// Upload the textures and register a material called <paramref name="name"/> using them; returns
    /// the material name for <c>ObjectHandle.Material</c>. Idempotent: calling again re-uploads the
    /// pixels into the same textures. Roughness/metalness factors are set to 1 when the ORM map is
    /// attached (the map holds the values), otherwise to the maps' averages.
    /// </summary>
    public string CreateMaterial(string name, MaterialShading shading = MaterialShading.Pbr, Color? tint = null)
        => ToMaterial(name, shading, tint).Name;

    /// <summary>As <see cref="CreateMaterial"/>, returning the <see cref="Material"/> itself for the
    /// object-first API: <c>w.Add(geo.ToMesh(), bricks.ToMaterial("bricks").WithUv(new(2, 2)))</c>.</summary>
    public Material ToMaterial(string name, MaterialShading shading = MaterialShading.Pbr, Color? tint = null)
    {
        var tex = ToTextures(name);
        if (MaterialManager.TryPeek(name, out var existing))
        {
            existing.Color = tint ?? existing.Color;
            return existing;
        }
        var m = new Material(name, tex.Albedo.Name, tint ?? Color.White) { Shading = shading };
        MaterialManager.Register(m);
        m.SetNormalTexture(tex.Normal);
        m.SetOrmTexture(tex.Orm);
        m.Roughness = 1f;   // the ORM map holds the values; factors multiply it
        m.Metallic = 1f;
        return m;
    }

    private static float Average(FloatMap f)
    {
        double s = 0;
        foreach (var v in f.Data)
            s += v;
        return (float)(s / f.Data.Length);
    }

    /// <summary>Write <c>prefix_albedo.png</c>, <c>_normal.png</c>, <c>_orm.png</c>, <c>_height.png</c>.</summary>
    public SurfaceMaps SavePngs(string prefix)
    {
        Albedo.SavePng(prefix + "_albedo.png");
        NormalMap().SavePng(prefix + "_normal.png");
        OrmMap().SavePng(prefix + "_orm.png");
        Height.SavePng(prefix + "_height.png");
        return this;
    }
}

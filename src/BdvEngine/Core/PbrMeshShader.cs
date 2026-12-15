using System.Numerics;

namespace BdvEngine;

/// <summary>PBR shader — Cook-Torrance GGX with metallic/roughness (and glTF ORM maps), over up to
/// <see cref="MeshShader.MaxLights"/> scene lights, hemisphere ambient and a cheap environment
/// reflection. Outputs linear HDR under post-processing, or Reinhard + gamma without it (the
/// original look). Generated from <see cref="SurfaceGlsl"/>.</summary>
public sealed class PbrMeshShader : MeshShader
{
    public PbrMeshShader() : this(SurfaceFrame.Legacy) { }
    /// <summary>[integration] The program of frame variant <paramref name="frameKey"/> (<see cref="SurfaceFrame"/>).</summary>
    internal PbrMeshShader(int frameKey) : base("mesh_pbr") { SurfacePrograms.Tag(this, frameKey); Load(SurfaceGlsl.StaticVert, FragFor(frameKey)); }

    public override void SetFrame(in FrameParams f)
    {
        SetUniform("u_proj", f.Proj);
        SetUniform("u_view", f.View);
        SetSurfaceFrame(f);
    }

    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
    {
        SurfaceGlsl.BindObject(this, model, normalMatrix);   // [perf] cached locations
        SurfaceGlsl.BindMaterial(this, material);
    }

    /// <summary>Shared with the instanced and skinned variants so lighting can't drift between them.</summary>
    internal static string Frag => FragFor(SurfaceFrame.Legacy);
    private static readonly string?[] _frag = new string?[SurfaceFrame.Count];
    internal static string FragFor(int frameKey) => _frag[frameKey] ??= SurfaceGlsl.Fragment(MaterialShading.Pbr, frameKey);
}

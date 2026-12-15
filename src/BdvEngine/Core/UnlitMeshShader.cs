using System.Numerics;

namespace BdvEngine;

/// <summary>Flat, unlit shader — base colour × texture × vertex colour + emissive, ignores lighting.
/// For UI-ish 3D, glowing props, or debugging.</summary>
public sealed class UnlitMeshShader : MeshShader
{
    public UnlitMeshShader() : base("mesh_unlit") { SurfacePrograms.Tag(this, 0); Load(SurfaceGlsl.StaticVert, Frag); }

    public override void SetFrame(in FrameParams f)
    {
        SetUniform("u_proj", f.Proj);
        SetUniform("u_view", f.View);
        SetUniform("u_hdrOut", f.HdrOut ? 1 : 0);
        SetOutput(f);
    }

    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
    {
        SurfaceGlsl.BindObject(this, model, normalMatrix);   // [perf] cached locations
        SurfaceGlsl.BindMaterial(this, material);
    }

    /// <summary>Shared with the instanced variant so the two can't drift.</summary>
    internal static readonly string Frag = SurfaceGlsl.Fragment(MaterialShading.Unlit, 0);   // [integration] unlit: no frame variants
}

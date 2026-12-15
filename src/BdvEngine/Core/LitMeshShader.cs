using System.Numerics;

namespace BdvEngine;

/// <summary>Blinn-Phong lit shader (diffuse + specular) over up to <see cref="MeshShader.MaxLights"/>
/// scene lights (directional + point + spot). The default 3D look. Generated from
/// <see cref="SurfaceGlsl"/>, so it also understands vertex colours, normal / ORM / emissive maps,
/// UV transforms and flat shading.</summary>
public sealed class LitMeshShader : MeshShader
{
    public LitMeshShader() : this(SurfaceFrame.Legacy) { }
    /// <summary>[integration] The program of frame variant <paramref name="frameKey"/> (<see cref="SurfaceFrame"/>).</summary>
    internal LitMeshShader(int frameKey) : base("mesh_lit") { SurfacePrograms.Tag(this, frameKey); Load(SurfaceGlsl.StaticVert, FragFor(frameKey)); }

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
    internal static string FragFor(int frameKey) => _frag[frameKey] ??= SurfaceGlsl.Fragment(MaterialShading.Lit, frameKey);
}

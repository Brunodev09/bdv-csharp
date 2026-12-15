using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Base for the skinning shader family: same contract as <see cref="MeshShader"/> plus a joint
/// matrix palette bound per draw.
///
/// <para>The vertex stage is shared and the fragment stages are the SAME strings the static
/// shaders use (<c>LitMeshShader.Frag</c> / <c>PbrMeshShader.Frag</c>), so a skinned character and
/// a static prop light identically — a divergence there would be a miserable thing to chase.</para>
/// </summary>
public abstract class SkinnedMeshShader : MeshShader
{
    protected SkinnedMeshShader(string name) : base(name) { }

    /// <summary>Bind the joint palette for the next draw. Entries beyond <paramref name="count"/>
    /// are left stale — no vertex references them, because the loader validated joint indices.</summary>
    public void SetJoints(Matrix4x4[] palette, int count)
    {
        SetUniformArray("u_joints[0]", palette, Math.Min(count, Skin.MaxJoints));   // one call, no garbage
    }

    /// <summary>[materials] Engine skinned programs read the frame's joint buffer: this draw's palette starts at
    /// <paramref name="jointBase"/> (see <see cref="JointPaletteBuffer"/>). Programs that declare their own <c>u_joints</c>
    /// array (the three.js layer's) keep <see cref="SetJoints"/>.</summary>
    public void SetJointBase(int jointBase) => JointBuffer.Bind(this, jointBase);
    internal readonly JointPaletteBuffer.Binding JointBuffer = new();
    /// <summary>True when this program reads the joint buffer (else it takes <see cref="SetJoints"/>).</summary>
    internal bool UsesJointBuffer => JointBuffer.Present(this);

    /// <summary>
    /// Linear blend skinning. Weights are normalised in the shader because exporters routinely emit
    /// sums a hair off 1.0, and an unnormalised sum shows up as a mesh that subtly inflates or
    /// shrinks around the joints.
    ///
    /// <para>A vertex with no weights at all falls back to identity rather than collapsing to the
    /// origin — that failure mode looks like the model exploding toward its pivot and is easy to
    /// mistake for a bad bind pose.</para>
    /// </summary>
    protected static readonly string SkinVert = SurfaceGlsl.SkinnedVert;
}

/// <summary>Blinn-Phong skinned shader — the skinned twin of <see cref="LitMeshShader"/>.</summary>
public sealed class SkinnedLitMeshShader : SkinnedMeshShader
{
    public SkinnedLitMeshShader() : this(SurfaceFrame.Legacy) { }
    internal SkinnedLitMeshShader(int frameKey) : base("mesh_skinned_lit") { SurfacePrograms.Tag(this, frameKey); Load(SkinVert, LitMeshShader.FragFor(frameKey)); }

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
}

/// <summary>PBR-lite skinned shader — the skinned twin of <see cref="PbrMeshShader"/>, and the one
/// imported glTF characters land on (the loader marks glTF materials <c>Pbr</c>).</summary>
public sealed class SkinnedPbrMeshShader : SkinnedMeshShader
{
    public SkinnedPbrMeshShader() : this(SurfaceFrame.Legacy) { }
    internal SkinnedPbrMeshShader(int frameKey) : base("mesh_skinned_pbr") { SurfacePrograms.Tag(this, frameKey); Load(SkinVert, PbrMeshShader.FragFor(frameKey)); }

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
}

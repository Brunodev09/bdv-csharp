using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Base for the instanced shader family. Identical to <see cref="MeshShader"/> except that the
/// per-object model and normal matrices arrive as vertex attributes (divisor 1) rather than
/// uniforms — which is the whole point, since a uniform can only describe one object per draw.
///
/// <para>Fragment stages are the SAME strings the non-instanced shaders use, so an instanced tree
/// and a hand-placed one shade identically. Only the vertex stage differs.</para>
/// </summary>
public abstract class InstancedMeshShader : MeshShader
{
    protected InstancedMeshShader(string name) : base(name) { }

    /// <summary>Instanced draws take their transform per instance, so this only binds material
    /// state. The matrix arguments are ignored.</summary>
    public override void SetObject(in Matrix4x4 model, in Matrix4x4 normalMatrix, Material material)
        => SetMaterial(material);

    public abstract void SetMaterial(Material material);

    /// <summary>Positions/normals/uvs as usual, plus the model matrix at locations 5-8 and the
    /// normal matrix at 9-11.</summary>
    protected static readonly string InstancedVert = SurfaceGlsl.InstancedVert;
}

/// <summary>Instanced twin of <see cref="LitMeshShader"/>.</summary>
public sealed class InstancedLitMeshShader : InstancedMeshShader
{
    public InstancedLitMeshShader() : this(SurfaceFrame.Legacy) { }
    internal InstancedLitMeshShader(int frameKey) : base("mesh_inst_lit") { SurfacePrograms.Tag(this, frameKey); Load(InstancedVert, LitMeshShader.FragFor(frameKey)); }
    /// <summary>[wyrdmark-gpuinst] The GPU-instance twin (InstancePool draws: per-instance data fetched from the pool's records).</summary>
    internal InstancedLitMeshShader(int frameKey, GpuInstLayout gi, bool dither) : base("gi_mesh_inst_lit_" + gi.Key + (dither ? "_d" : ""))
    {
        SurfacePrograms.Tag(this, frameKey);
        Load(GpuInstGlsl.Vertex(InstancedVert, gi), GpuInstGlsl.Fragment(LitMeshShader.FragFor(frameKey), dither));
    }

    public override void SetFrame(in FrameParams f)
    {
        SetUniform("u_proj", f.Proj);
        SetUniform("u_view", f.View);
        SetSurfaceFrame(f);
    }

    public override void SetMaterial(Material material) => SurfaceGlsl.BindMaterial(this, material);
}

/// <summary>Instanced twin of <see cref="PbrMeshShader"/>.</summary>
public sealed class InstancedPbrMeshShader : InstancedMeshShader
{
    public InstancedPbrMeshShader() : this(SurfaceFrame.Legacy) { }
    internal InstancedPbrMeshShader(int frameKey) : base("mesh_inst_pbr") { SurfacePrograms.Tag(this, frameKey); Load(InstancedVert, PbrMeshShader.FragFor(frameKey)); }
    /// <summary>[wyrdmark-gpuinst] The GPU-instance twin.</summary>
    internal InstancedPbrMeshShader(int frameKey, GpuInstLayout gi, bool dither) : base("gi_mesh_inst_pbr_" + gi.Key + (dither ? "_d" : ""))
    {
        SurfacePrograms.Tag(this, frameKey);
        Load(GpuInstGlsl.Vertex(InstancedVert, gi), GpuInstGlsl.Fragment(PbrMeshShader.FragFor(frameKey), dither));
    }

    public override void SetFrame(in FrameParams f)
    {
        SetUniform("u_proj", f.Proj);
        SetUniform("u_view", f.View);
        SetSurfaceFrame(f);
    }

    public override void SetMaterial(Material material) => SurfaceGlsl.BindMaterial(this, material);
}

/// <summary>Instanced twin of <see cref="UnlitMeshShader"/>.</summary>
public sealed class InstancedUnlitMeshShader : InstancedMeshShader
{
    public InstancedUnlitMeshShader() : base("mesh_inst_unlit") { SurfacePrograms.Tag(this, 0); Load(InstancedVert, UnlitMeshShader.Frag); }
    /// <summary>[wyrdmark-gpuinst] The GPU-instance twin.</summary>
    internal InstancedUnlitMeshShader(GpuInstLayout gi, bool dither) : base("gi_mesh_inst_unlit_" + gi.Key + (dither ? "_d" : ""))
    {
        SurfacePrograms.Tag(this, 0);
        Load(GpuInstGlsl.Vertex(InstancedVert, gi), GpuInstGlsl.Fragment(UnlitMeshShader.Frag, dither));
    }

    public override void SetFrame(in FrameParams f)
    {
        SetUniform("u_proj", f.Proj);
        SetUniform("u_view", f.View);
        SetUniform("u_hdrOut", f.HdrOut ? 1 : 0);
        SetOutput(f);
    }

    public override void SetMaterial(Material material) => SurfaceGlsl.BindMaterial(this, material);
}

/// <summary>Depth-only instanced shader for the shadow pass.</summary>
public sealed class InstancedDepthShader : Shader
{
    public InstancedDepthShader() : this(false) { }   // [malleus-perf2]
    internal InstancedDepthShader(bool solid) : base(solid ? "depth_inst_solid" : "depth_inst") { _solid = solid; Load(Vert, solid ? DepthShader.SolidFrag : DepthShader.Frag); }   // [malleus-perf2]
    private readonly bool _solid;   // [malleus-perf2] the solid variant: no cutoff discard, no cutoff uniform

    public void SetFrame(in Matrix4x4 lightViewProj) => SetUniform("u_lightViewProj", lightViewProj);

    /// <summary>Per-batch, not per-instance: every instance in a batch shares one material.</summary>
    public void SetMaterial(Material material)
    {
        if (!_solid)
            DepthShader.BindCutout(this, material);
    }   // [malleus-perf2]

    private const string Vert = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 2) in vec2 a_uv;
layout(location = 5) in mat4 i_model;
uniform mat4 u_lightViewProj;
out vec2 v_uv;
void main() {
    gl_Position = u_lightViewProj * i_model * vec4(a_pos, 1.0);
    v_uv = a_uv;
}";
}

/// <summary>[attributes] A custom <see cref="MeshShader"/> that instances only on an explicit
/// <see cref="InstancedMeshComponent"/> (not in the automatic (mesh, material) batches). three.js ShaderMaterials work
/// this way: their GLSL handles <c>instanceMatrix</c> itself, so batching ordinary meshes into an instanced draw would
/// collapse them; on an <c>InstancedMesh</c> the variant is exactly what they expect.</summary>
public interface IExplicitInstancing
{
    InstancedMeshShader? ExplicitInstancedVariant
    {
        get;
    }
}

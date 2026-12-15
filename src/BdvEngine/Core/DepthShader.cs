using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Depth-only shaders for the shadow pass. No lighting, no textures, no colour attachment — the
/// only output is the fragment depth the main pass compares against.
///
/// <para>Two variants for the same reason the main pass has two: a skinned mesh has to be posed by
/// its joint palette before its depth means anything, or an animated character would cast the
/// shadow of its bind pose.</para>
/// </summary>
public sealed class DepthShader : Shader
{
    public DepthShader() : this(false) { }
    /// <summary>[malleus-perf2] <paramref name="solid"/>: for casters that never cut — the fragment stage has no discard (see
    /// <see cref="SolidFrag"/>).</summary>
    internal DepthShader(bool solid) : base(solid ? "depth_only_solid" : "depth_only") { Solid = solid; Load(Vert, solid ? SolidFrag : Frag); }
    internal readonly bool Solid;

    public void SetFrame(in Matrix4x4 lightViewProj) => SetUniform("u_lightViewProj", lightViewProj);

    public void SetObject(in Matrix4x4 model, Material material)
    {
        SetUniform("u_model", model);
        if (!Solid)
            BindCutout(this, material);
    }

    /// <summary>[malleus-perf2] The depth fragment stage of a caster that never cuts: nothing to do, and no discard — a
    /// program that may discard keeps a tile GPU from deciding depth before shading (every rasterised fragment of every
    /// caster ran the alpha test's code). The depth written is the same.</summary>
    internal const string SolidFrag = @"#version 410 core
in vec2 v_uv;
void main() { }";

    /// <summary>Bind the alpha-test state shared by every depth variant. The texture is bound only
    /// for a cutout material; otherwise the cutoff is 0 and the fragment never samples, so an
    /// opaque depth pass costs exactly what it did before.</summary>
    internal static void BindCutout(Shader shader, Material material)
    {
        float cutoff = material.EffectiveCutoff;
        shader.SetUniform("u_alphaCutoff", cutoff);
        // [shadows] a cutout casts exactly what the colour pass shows: the same uv transform, colour alpha and alpha map
        if (cutoff > 0f)
        {
            shader.SetUniform("u_uvTransform", new Vector4(material.UvScale.X, material.UvScale.Y, material.UvOffset.X, material.UvOffset.Y));
            shader.SetUniform("u_cutAlpha", material.ColorLinear.W);
            shader.SetUniform("u_cutFlags", material.AlphaMap != null ? 1 : 0);
            if (material.AlphaMap is { } am)
            {
                am.Activate(DepthAlphaMapUnit);
                shader.SetUniform("u_alphaMap", DepthAlphaMapUnit);
                Gfx.Ctx.ActiveTexture(Silk.NET.OpenGL.TextureUnit.Texture0);
            }
        }
        // Bind the texture even for an opaque material. The sampler is declared either way, and an
        // unbound unit makes the driver warn about an unloadable texture; binding is a cheap state
        // change, while the FETCH is what the cutoff branch actually avoids.
        if (material.DiffuseTexture == null)
            return;
        material.DiffuseTexture.Activate(0);
        shader.SetUniform("u_diffuse", 0);
    }

    /// <summary>[shadows] Unit of a cutout's alpha map in the depth programs (unit 15, the colour pass's, is the batched depth
    /// program's item buffer).</summary>
    internal const int DepthAlphaMapUnit = 3;

    /// <summary>
    /// Depth-only fragment stage with alpha testing.
    ///
    /// <para>This is what makes a leaf card cast a leaf-shaped shadow instead of the rectangle it
    /// is modelled as. The cutoff is a uniform, so the branch is coherent across the whole draw and
    /// an opaque material never touches the texture unit.</para>
    /// </summary>
    internal const string Frag = @"#version 410 core
in vec2 v_uv;
uniform sampler2D u_diffuse;
uniform sampler2D u_alphaMap;
uniform float u_alphaCutoff;
uniform vec4 u_uvTransform;   // [shadows] the material's uv scale / offset, colour alpha and alpha map (cutouts only)
uniform float u_cutAlpha;
uniform int u_cutFlags;
void main() {
    if (u_alphaCutoff > 0.0) {
        vec2 uv = v_uv * u_uvTransform.xy + u_uvTransform.zw;
        float a = texture(u_diffuse, uv).a * u_cutAlpha;
        if ((u_cutFlags & 1) != 0) a *= texture(u_alphaMap, uv).g;
        if (a < u_alphaCutoff) discard;
    }
    // Depth is written automatically for whatever survives.
}";

    internal const string Vert = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 2) in vec2 a_uv;
uniform mat4 u_lightViewProj, u_model;
out vec2 v_uv;
void main() {
    gl_Position = u_lightViewProj * u_model * vec4(a_pos, 1.0);
    v_uv = a_uv;
}";
}

/// <summary>Depth-only shader for skinned meshes — same skinning maths as
/// <see cref="SkinnedMeshShader"/>, so a posed character casts a posed shadow.</summary>
public sealed class SkinnedDepthShader : Shader
{
    public SkinnedDepthShader() : this(false) { }
    internal SkinnedDepthShader(bool solid) : base(solid ? "depth_only_skinned_solid" : "depth_only_skinned") { _solid = solid; Load(Vert, solid ? DepthShader.SolidFrag : DepthShader.Frag); }   // [malleus-perf2]
    private readonly bool _solid;

    public void SetFrame(in Matrix4x4 lightViewProj) => SetUniform("u_lightViewProj", lightViewProj);

    public void SetObject(in Matrix4x4 model, Material material)
    {
        SetUniform("u_model", model);
        if (!_solid)
            DepthShader.BindCutout(this, material);   // [malleus-perf2]
    }

    public void SetJoints(Matrix4x4[] palette, int count)
    {
        SetUniformArray("u_joints[0]", palette, Math.Min(count, Skin.MaxJoints));   // one call, no garbage
    }

    /// <summary>[materials] This draw's palette in the frame's joint buffer.</summary>
    public void SetJointBase(int jointBase) => JointBuffer.Bind(this, jointBase);
    internal readonly JointPaletteBuffer.Binding JointBuffer = new();

    private const string Vert = @"#version 410 core
#define MAX_JOINTS 64
layout(location = 0) in vec3 a_pos;
layout(location = 2) in vec2 a_uv;
layout(location = 3) in vec4 a_joints;
layout(location = 4) in vec4 a_weights;
uniform mat4 u_lightViewProj, u_model;
" + SurfaceGlsl.JointBufferGlsl + @"
out vec2 v_uv;

void main() {
    v_uv = a_uv;
    float wsum = dot(a_weights, vec4(1.0));
    mat4 skin;
    if (wsum > 1e-5) {
        vec4 w = a_weights / wsum;
        skin = w.x * bdvJoint(a_joints.x)
             + w.y * bdvJoint(a_joints.y)
             + w.z * bdvJoint(a_joints.z)
             + w.w * bdvJoint(a_joints.w);
    } else {
        skin = mat4(1.0);
    }
    gl_Position = u_lightViewProj * u_model * (skin * vec4(a_pos, 1.0));
}";
}

/// <summary>[batching] Depth-only program for an automatic shadow batch: the same <c>lightViewProj · model · position</c> as
/// <see cref="DepthShader"/> / <see cref="InstancedDepthShader"/>, with each vertex's model matrix fetched from the item
/// buffer texture (4 texels per item) by its item index.</summary>
internal sealed class BatchedDepthShader : Shader
{
    public BatchedDepthShader() : base("depth_batched")
    {
        Load(Vert, DepthShader.Frag);
        Use();
        SetUniform("bdvItems", BatchedMeshShader.ItemUnit);
    }

    public void SetFrame(in Matrix4x4 lightViewProj) => SetUniform("u_lightViewProj", lightViewProj);
    public void SetMaterial(Material material) => DepthShader.BindCutout(this, material);

    private const string Vert = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 2) in vec2 a_uv;
layout(location = 14) in float bdvItem;
uniform mat4 u_lightViewProj;
uniform samplerBuffer bdvItems;
out vec2 v_uv;
void main() {
    int b = int(bdvItem) * 4;
    mat4 m = mat4(texelFetch(bdvItems, b), texelFetch(bdvItems, b + 1), texelFetch(bdvItems, b + 2), texelFetch(bdvItems, b + 3));
    gl_Position = u_lightViewProj * m * vec4(a_pos, 1.0);
    v_uv = a_uv;
}";
}

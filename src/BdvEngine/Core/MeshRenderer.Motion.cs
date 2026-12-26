using System.Numerics;
using System.Runtime.InteropServices;
using BdvEngine.Rhi;
using Silk.NET.OpenGL;

namespace BdvEngine;

// [upscale] What moved since the last frame. Temporal upscaling reuses last frame's picture, and the camera's motion
// alone does not say where a walking creature was. While it runs, the world's scene walk remembers every mesh's
// transform and every skeleton's pose; the ones that changed are drawn once more, writing how far each of their visible
// pixels travelled (docs/native/postfx2.md §6b). Vertex movement inside a hook (wind) and instances moving inside one
// InstancedMeshComponent are not known here: those pixels use the camera's motion and the resolve's clipping.
internal sealed partial class MeshRenderer
{
    private struct MovingMesh
    {
        public Matrix4x4 World;
        public Matrix4x4 Previous;
        public Mesh Mesh;
        /// <summary>First joints of this frame's and last frame's pose in <see cref="_motionJoints"/>; -1 for a rigid
        /// mesh.</summary>
        public int Joints;
        public int PreviousJoints;
    }

    /// <summary>The next render remembers transforms and collects what moved.</summary>
    internal bool TrackMotion;

    private readonly List<MovingMesh> _moving = new();
    private readonly JointPaletteBuffer _motionJoints = new();
    private MotionShader? _motionRigid;
    private MotionShader? _motionSkinned;

    /// <summary>Meshes drawn by the last <see cref="DrawMotion"/> (tests, statistics).</summary>
    internal int MovingDrawn
    {
        get; private set;
    }

    private void BeginMotion()
    {
        _moving.Clear();
        _motionJoints.Begin();
    }

    private void NoteMotion(MeshComponent component, in Matrix4x4 world)
    {
        bool seen = component.MotionFrame == _frame - 1;
        if (seen && component.MotionWorld != world && !component.Material.IsTransparent)
        {
            _moving.Add(new MovingMesh
            {
                World = world,
                Previous = component.MotionWorld,
                Mesh = component.Mesh,
                Joints = -1,
                PreviousJoints = -1,
            });
        }
        component.MotionWorld = world;
        component.MotionFrame = _frame;
    }

    /// <summary>After <see cref="AppendPalette"/>: the skin holds this frame's pose.</summary>
    private void NoteMotion(SkinnedMeshComponent component, in Matrix4x4 world)
    {
        int count = component.Skin.JointCount;
        var pose = component.Skin.JointMatrices.AsSpan(0, count);
        var last = component.MotionPose;
        bool seen = component.MotionFrame == _frame - 1 && last != null && last.Length == count;
        if (last == null || last.Length != count)
            last = component.MotionPose = new Matrix4x4[count];
        if (seen && !component.Material.IsTransparent && !(component.MotionWorld == world && pose.SequenceEqual(last)))
        {
            _moving.Add(new MovingMesh
            {
                World = world,
                Previous = component.MotionWorld,
                Mesh = component.Mesh,
                Joints = _motionJoints.Append(component.Skin.JointMatrices, count),
                PreviousJoints = _motionJoints.Append(last, count),
            });
        }
        pose.CopyTo(last);
        component.MotionWorld = world;
        component.MotionFrame = _frame;
    }

    /// <summary>Draws the moving meshes into the bound target: the motion of each visible pixel in window fractions,
    /// its view distance last frame, alpha 1.
    /// <paramref name="now"/> and <paramref name="before"/> are the unjittered view-projections of this and the last
    /// frame, <paramref name="rendered"/> the one the world was drawn with.</summary>
    internal void DrawMotion(in Matrix4x4 now, in Matrix4x4 before, in Matrix4x4 rendered)
    {
        MovingDrawn = 0;
        if (_moving.Count == 0)
            return;
        _motionJoints.Upload(_gl);
        ForceResetRawState();
        _gl.Disable(EnableCap.DepthTest);
        _gl.Disable(EnableCap.CullFace);
        _gl.Disable(EnableCap.Blend);
        _gl.DepthMask(false);
        _gl.ColorMask(true, true, true, true);
        var frustum = new Frustum(now);
        MotionShader? bound = null;
        foreach (ref readonly var item in CollectionsMarshal.AsSpan(_moving))
        {
            if (!InView(frustum, item.Mesh, item.World, pad: item.Joints >= 0 ? 0.5f : 0f))
                continue;
            var shader = item.Joints >= 0
                ? _motionSkinned ??= new MotionShader(skinned: true)
                : _motionRigid ??= new MotionShader(skinned: false);
            if (!ReferenceEquals(shader, bound))
            {
                shader.Use();
                shader.SetFrame(now, before, rendered);
                _gl.ActiveTexture(TextureUnit.Texture0);
                _gl.BindTexture(TextureTarget.Texture2D, SceneTextures.DepthName);
                if (item.Joints >= 0)
                    _motionJoints.BindUnit(_gl);
                bound = shader;
            }
            shader.SetObject(item.World, item.Previous, item.Joints, item.PreviousJoints);
            item.Mesh.Draw();
            MovingDrawn++;
        }
        _gl.DepthMask(true);
        _gl.Enable(EnableCap.DepthTest);
    }

    private void DisposeMotion()
    {
        _motionRigid?.Dispose();
        _motionSkinned?.Dispose();
        _motionJoints.Dispose();
        _motionRigid = null;
        _motionSkinned = null;
    }
}

/// <summary>[upscale] Writes how far a moving mesh's visible pixels travelled since the last frame. There is no depth
/// test: a fragment counts when it lies at the depth the world pass left there, which also takes care of cut-out leaves
/// and hair.
/// </summary>
internal sealed class MotionShader : Shader
{
    public MotionShader(bool skinned) : base(skinned ? "motion_skinned" : "motion_rigid")
    {
        Load(skinned ? SkinnedVertex : RigidVertex, Fragment);
    }

    private readonly JointPaletteBuffer.Binding _joints = new();

    public void SetFrame(in Matrix4x4 now, in Matrix4x4 before, in Matrix4x4 rendered)
    {
        SetUniform("u_now", now);
        SetUniform("u_before", before);
        SetUniform("u_rendered", rendered);
        SetUniform("u_depth", 0);
        SetUniform("u_sceneDepthProj", SceneTextures.DepthProj);
    }

    public void SetObject(in Matrix4x4 model, in Matrix4x4 previousModel, int joints, int previousJoints)
    {
        SetUniform("u_model", model);
        SetUniform("u_previousModel", previousModel);
        if (joints < 0)
            return;
        _joints.Bind(this, joints);
        SetUniform("u_previousJoints", previousJoints);
    }

    private const string Transform = @"
uniform mat4 u_now, u_before, u_rendered, u_model, u_previousModel;
out vec4 v_now;
out vec4 v_before;
out vec4 v_rendered;
void place(vec4 position, vec4 previous) {
    vec4 world = u_model * position;
    v_now = u_now * world;
    v_before = u_before * (u_previousModel * previous);
    v_rendered = u_rendered * world;
    gl_Position = v_rendered;
}
";

    private const string RigidVertex = @"#version 410 core
layout(location = 0) in vec3 a_pos;
" + Transform + @"
void main() { place(vec4(a_pos, 1.0), vec4(a_pos, 1.0)); }";

    private const string SkinnedVertex = @"#version 410 core
layout(location = 0) in vec3 a_pos;
layout(location = 3) in vec4 a_joints;
layout(location = 4) in vec4 a_weights;
uniform int u_previousJoints;
" + SurfaceGlsl.JointBufferGlsl + Transform + @"
mat4 previousJoint(float joint) {
    int at = (u_previousJoints + int(joint)) * 4;
    return mat4(texelFetch(u_jointBuf, at), texelFetch(u_jointBuf, at + 1), texelFetch(u_jointBuf, at + 2),
        texelFetch(u_jointBuf, at + 3));
}
void main() {
    vec4 rest = vec4(a_pos, 1.0);
    float total = dot(a_weights, vec4(1.0));
    if (total <= 1e-5) { place(rest, rest); return; }
    vec4 w = a_weights / total;
    mat4 pose = w.x * bdvJoint(a_joints.x) + w.y * bdvJoint(a_joints.y) + w.z * bdvJoint(a_joints.z)
        + w.w * bdvJoint(a_joints.w);
    mat4 last = w.x * previousJoint(a_joints.x) + w.y * previousJoint(a_joints.y) + w.z * previousJoint(a_joints.z)
        + w.w * previousJoint(a_joints.w);
    place(pose * rest, last * rest);
}";

    private const string Fragment = @"#version 410 core
in vec4 v_now;
in vec4 v_before;
in vec4 v_rendered;
uniform sampler2D u_depth;
uniform vec4 u_sceneDepthProj;
out vec4 fragColor;
float viewDistance(float depth) {
    float n = depth * 2.0 - 1.0;
    return -(u_sceneDepthProj.y - n * u_sceneDepthProj.w) / (n * u_sceneDepthProj.z - u_sceneDepthProj.x);
}
void main() {
    ivec2 size = textureSize(u_depth, 0);
    vec2 at = v_rendered.xy / v_rendered.w * 0.5 + 0.5;
    float scene = viewDistance(texelFetch(u_depth, clamp(ivec2(at * vec2(size)), ivec2(0), size - 1), 0).r);
    if (abs(scene - v_rendered.w) > 0.004 + 0.01 * v_rendered.w || v_before.w <= 0.0) discard;
    vec2 travelled = (v_now.xy / v_now.w - v_before.xy / v_before.w) * 0.5;
    fragColor = vec4(travelled, v_before.w, 1.0);
}";
}

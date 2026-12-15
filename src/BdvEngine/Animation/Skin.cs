using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A skeleton binding: the joint nodes a skinned mesh deforms with, and the inverse bind matrix
/// that takes each vertex from model space into that joint's local space.
///
/// <para>The joints are ordinary <see cref="SimObject"/>s in the scene graph — the same nodes an
/// <see cref="Animator"/> writes transforms into, and the same nodes the renderer already rebakes
/// world matrices for. Nothing about skinning needs a parallel hierarchy; a skeleton is just part
/// of the scene, which is what makes "animate a bone" and "parent a sword to a hand" the same
/// operation.</para>
///
/// <para>Per the glTF spec the palette entry for joint <c>i</c> is</para>
/// <code>
/// jointMatrix[i] = inverse(meshWorldMatrix) * jointWorldMatrix[i] * inverseBindMatrix[i]
/// </code>
/// <para>The leading inverse cancels the mesh node's own transform, which the vertex shader
/// re-applies via <c>u_model</c> — so a skinned mesh can still be moved, scaled and parented like
/// any other object.</para>
///
/// <para>Several meshes may share one Skin (a character split by material, or armor bound with
/// <see cref="SkeletonBinding.BindSkinnedMeshes"/>): the palette is computed once per frame per
/// mesh-world matrix, so sharing costs nothing when the meshes sit on the same node and stays
/// correct when they don't.</para>
/// </summary>
public sealed class Skin
{
    /// <summary>Palette size cap. Also the shaders' <c>MAX_JOINTS</c> — keep them in step. 64 mat4s
    /// is comfortably inside the vertex-uniform budget of every GL 4.1 driver we target.</summary>
    public const int MaxJoints = 64;

    /// <summary>The joint nodes, in the order the mesh's JOINTS_0 indices refer to.</summary>
    public readonly SimObject[] Joints;

    /// <summary>Model-space → joint-space, one per joint, straight from the glTF accessor.</summary>
    public readonly Matrix4x4[] InverseBind;

    /// <summary>Scratch palette, rewritten each frame by <see cref="UpdatePalette"/>. Shared by
    /// every mesh using this skin, so it's computed once per frame, not once per draw.</summary>
    public readonly Matrix4x4[] JointMatrices;

    private int _lastUpdatedFrame = -1;
    private Matrix4x4 _lastMeshWorld;

    public Skin(SimObject[] joints, Matrix4x4[] inverseBind)
    {
        if (joints.Length != inverseBind.Length)
            throw new ArgumentException(
                $"Skin: {joints.Length} joints but {inverseBind.Length} inverse bind matrices.");
        if (joints.Length > MaxJoints)
            throw new NotSupportedException(
                $"Skin has {joints.Length} joints; the shader palette holds {MaxJoints}. " +
                "Split the mesh or raise Skin.MaxJoints and the shaders' MAX_JOINTS together.");

        Joints = joints;
        InverseBind = inverseBind;
        JointMatrices = new Matrix4x4[joints.Length];
        for (int i = 0; i < JointMatrices.Length; i++)
            JointMatrices[i] = Matrix4x4.Identity;
    }

    /// <summary>
    /// A skin whose bind pose is the joints' pose RIGHT NOW, relative to <paramref name="meshNode"/>
    /// — for skinning geometry made in code to a skeleton made in code. Pose the skeleton at rest,
    /// build the mesh in <paramref name="meshNode"/>'s space, call this.
    /// </summary>
    public static Skin Bind(SimObject meshNode, params SimObject[] joints)
    {
        var meshWorld = Rig.WorldMatrixOf(meshNode);
        if (!Matrix4x4.Invert(meshWorld, out var meshInv))
            meshInv = Matrix4x4.Identity;
        var inv = new Matrix4x4[joints.Length];
        for (int i = 0; i < joints.Length; i++)
        {
            // joint-in-mesh-space = jointWorld * inverse(meshWorld); the inverse bind undoes it.
            var jointInMesh = Rig.WorldMatrixOf(joints[i]) * meshInv;
            inv[i] = Matrix4x4.Invert(jointInMesh, out var ib) ? ib : Matrix4x4.Identity;
        }
        return new Skin(joints, inv);
    }

    public int JointCount => JointMatrices.Length;   // [malleus-people] = Joints.Length for a node skin; the palette size for a pose-buffer skin

    // ── [malleus-people] pose-buffer skins ──
    /// <summary>[malleus-people] True for a POSE-BUFFER skin (<see cref="Skin(int)"/>): no joint nodes; the owner writes
    /// <see cref="JointMatrices"/> itself in MESH space (palette[i] = inverseBind[i] × jointInMesh[i]) after each animation
    /// tick and the renderer uploads it as is (<see cref="UpdatePalette"/> is a no-op). For procedural / crowd animation that
    /// evaluates the skeleton as arrays (SIMD, worker threads) — 60 bones per body need no 60 scene nodes, no per-frame world
    /// matrix walk and no palette recompute between ticks; the mesh node's transform still moves the body every frame.</summary>
    public bool PoseBuffer
    {
        get;
    }
    /// <summary>[malleus-people] Bumped by the owner of a pose-buffer skin when it rewrites the palette (diagnostics).</summary>
    public int PoseVersion;

    /// <summary>[malleus-people] A pose-buffer skin of <paramref name="jointCount"/> joints (palette = identity until written).</summary>
    public Skin(int jointCount)
    {
        if (jointCount > MaxJoints)
            throw new NotSupportedException($"Skin has {jointCount} joints; the shader palette holds {MaxJoints}.");
        Joints = Array.Empty<SimObject>();
        InverseBind = new Matrix4x4[jointCount];
        JointMatrices = new Matrix4x4[jointCount];
        for (int i = 0; i < jointCount; i++)
        {
            InverseBind[i] = Matrix4x4.Identity;
            JointMatrices[i] = Matrix4x4.Identity;
        }
        PoseBuffer = true;
    }

    /// <summary>Recompute the palette from the joints' current world matrices. Idempotent within a
    /// frame for a given mesh transform: several meshes sharing one skin on one node (a character
    /// split by material) only pay once.</summary>
    public void UpdatePalette(in Matrix4x4 meshWorld, int frame)
    {
        if (PoseBuffer)
            return;   // [malleus-people] the owner wrote the mesh-space palette
        if (_lastUpdatedFrame == frame && _lastMeshWorld == meshWorld)
            return;
        _lastUpdatedFrame = frame;
        _lastMeshWorld = meshWorld;

        // A non-invertible mesh transform means a zero scale somewhere; identity keeps the mesh
        // drawable (in the wrong place) rather than filling the palette with NaNs.
        if (!Matrix4x4.Invert(meshWorld, out var invMeshWorld))
            invMeshWorld = Matrix4x4.Identity;

        for (int i = 0; i < Joints.Length; i++)
            JointMatrices[i] = InverseBind[i] * Joints[i].WorldMatrix * invMeshWorld;
    }

    /// <summary>CPU-skin one vertex to WORLD space with the joints' current baked world matrices —
    /// what the vertex shader computes, for tests, picking against a posed mesh, or attaching an
    /// effect to a point on the skin. [malleus-people] A pose-buffer skin has no joint nodes: it returns MESH space (=
    /// <see cref="SkinVertexMesh"/>; carry it to world with the mesh node's world matrix).</summary>
    public Vector3 SkinVertex(Vector3 position, ReadOnlySpan<int> joints, ReadOnlySpan<float> weights)
    {
        if (PoseBuffer)
            return SkinVertexMesh(position, joints, weights);   // [malleus-people] mesh space (no joint nodes)
        Vector3 sum = Vector3.Zero;
        float wsum = 0f;
        for (int k = 0; k < joints.Length && k < weights.Length; k++)
        {
            float w = weights[k];
            if (w <= 0f)
                continue;
            sum += Vector3.Transform(position, InverseBind[joints[k]] * Joints[joints[k]].WorldMatrix) * w;
            wsum += w;
        }
        return wsum > 1e-6f ? sum / wsum : position;
    }

    /// <summary>[malleus-people] Joint <paramref name="j"/>'s world skinning matrix (inverseBind × jointWorld) for either
    /// kind of skin: a pose-buffer skin's mesh-space palette entry carried to world by <paramref name="meshWorld"/>. For CPU
    /// skinning in tools (picking, editor overlays).</summary>
    public Matrix4x4 WorldPalette(int j, in Matrix4x4 meshWorld) => PoseBuffer ? JointMatrices[j] * meshWorld : InverseBind[j] * Joints[j].WorldMatrix;

    /// <summary>[malleus-people] CPU-skin one vertex with the current palette, in MESH space (what the vertex shader computes
    /// before the model matrix): attach effects to a skinned surface point of a pose-buffer skin.</summary>
    public Vector3 SkinVertexMesh(Vector3 position, ReadOnlySpan<int> joints, ReadOnlySpan<float> weights)
    {
        Vector3 sum = Vector3.Zero;
        float wsum = 0f;
        for (int k = 0; k < joints.Length && k < weights.Length; k++)
        {
            float w = weights[k];
            if (w <= 0f)
                continue;
            sum += Vector3.Transform(position, JointMatrices[joints[k]]) * w;
            wsum += w;
        }
        return wsum > 1e-6f ? sum / wsum : position;
    }
}

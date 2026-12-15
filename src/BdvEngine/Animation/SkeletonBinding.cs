using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Sharing a skeleton: rigid attachments (a sword in a hand) and skinned attachments (armor or
/// clothing exported against the same joint names, deforming with the character's skeleton).
/// </summary>
public static class SkeletonBinding
{
    /// <summary>What <see cref="BindSkinnedMeshes"/> did.</summary>
    public readonly record struct Report(int Meshes, int SharedSkins, int RemappedSkins, IReadOnlyList<string> UnmatchedJoints)
    {
        public bool Complete => UnmatchedJoints.Count == 0;
        public override string ToString()
            => $"{Meshes} skinned mesh(es): {SharedSkins} sharing the character's palette, {RemappedSkins} remapped" +
               (UnmatchedJoints.Count > 0 ? $"; unmatched joints: {string.Join(", ", UnmatchedJoints)}" : "");
    }

    /// <summary>Parent <paramref name="obj"/> to <paramref name="joint"/> at a local offset. The object
    /// leaves its previous parent; its components are loaded if the joint is live and it isn't.</summary>
    public static SimObject Attach(SimObject joint, SimObject obj, Vector3 position, Quaternion rotation)
    {
        obj.Parent?.RemoveChild(obj);
        joint.AddChild(obj);
        obj.Transform.Position = position;
        obj.Transform.Orientation = rotation;
        obj.Transform.UseOrientation = true;
        if (joint.IsLoaded && !obj.IsLoaded)
            obj.Load();
        return obj;
    }

    /// <summary>Attach by joint name, searching <paramref name="skeletonRoot"/>'s hierarchy (for
    /// characters without an Animator).</summary>
    public static SimObject Attach(SimObject skeletonRoot, string joint, SimObject obj, Vector3 position = default, Quaternion? rotation = null)
    {
        var j = Rig.From(skeletonRoot)[joint]
                ?? throw new KeyNotFoundException($"Attach: no joint '{joint}' under '{skeletonRoot.Name}'.");
        return Attach(j, obj, position, rotation ?? Quaternion.Identity);
    }

    /// <summary>
    /// Make every <see cref="SkinnedMeshComponent"/> under <paramref name="attachment"/> deform with
    /// the skeleton under <paramref name="skeletonRoot"/>, matching joints BY NAME.
    ///
    /// <list type="number">
    /// <item>Each attachment skin's joints are looked up on the character. When the result is the
    /// same joint list (same order, same inverse binds) as one of the character's own skins, the
    /// attachment SHARES that <see cref="Skin"/> — one palette per frame for body and armor alike.
    /// Otherwise it gets a remapped skin over the character's joints with its own inverse binds.</item>
    /// <item>The attachment is re-parented under the character at identity, so culling bounds
    /// travel with the character (the vertices only depend on the joints either way).</item>
    /// <item>The attachment's own copies of the joints are detached; anything rigid parented to
    /// them (a buckle on the armor's "chest" bone) moves to the matching character joint. Its own
    /// <see cref="Animator"/>, if it shipped clips, is removed.</item>
    /// </list>
    /// Unmatched joints keep the attachment's own node and are reported (and logged).
    /// </summary>
    public static Report BindSkinnedMeshes(SimObject attachment, SimObject skeletonRoot, Rig? characterRig = null)
    {
        var rig = characterRig ?? Rig.From(skeletonRoot);
        var characterSkins = new List<Skin>();
        CollectSkins(skeletonRoot, characterSkins, exclude: attachment);

        var meshes = new List<SkinnedMeshComponent>();
        CollectSkinned(attachment, meshes);

        var remap = new Dictionary<Skin, Skin>(ReferenceEqualityComparer.Instance);
        var armorJoints = new HashSet<SimObject>(ReferenceEqualityComparer.Instance);
        var jointMap = new Dictionary<SimObject, SimObject>(ReferenceEqualityComparer.Instance);
        var unmatched = new List<string>();
        int shared = 0, remapped = 0;

        foreach (var smc in meshes)
        {
            var skin = smc.Skin;
            if (!remap.TryGetValue(skin, out var target))
            {
                var joints = new SimObject[skin.JointCount];
                for (int i = 0; i < joints.Length; i++)
                {
                    var own = skin.Joints[i];
                    armorJoints.Add(own);
                    var match = rig.IndexOf(own.Name) is var idx and >= 0 ? rig[idx] : null;
                    if (match == null || IsUnder(match, attachment))
                    {
                        if (!unmatched.Contains(own.Name))
                            unmatched.Add(own.Name);
                        joints[i] = own;
                    }
                    else
                    {
                        joints[i] = match;
                        jointMap[own] = match;
                    }
                }
                target = FindEquivalent(characterSkins, joints, skin.InverseBind) ?? new Skin(joints, skin.InverseBind);
                if (characterSkins.Contains(target))
                    shared++;
                else
                    remapped++;
                remap[skin] = target;
            }
            smc.SetSkin(target);
        }

        // Re-home: the attachment under the character, its duplicate joints out of the scene.
        if (!ReferenceEquals(attachment.Parent, skeletonRoot))
        {
            attachment.Parent?.RemoveChild(attachment);
            skeletonRoot.AddChild(attachment);
        }
        attachment.Transform.Position = Vector3.Zero;
        attachment.Transform.Orientation = Quaternion.Identity;
        attachment.Transform.UseOrientation = true;
        attachment.Transform.Scale = Vector3.One;

        foreach (var own in armorJoints)
        {
            if (!jointMap.TryGetValue(own, out var match))
                continue;
            // Rigid pieces hanging off an attachment bone follow the character's bone instead.
            var children = own.Children.ToArray();
            foreach (var c in children)
            {
                if (armorJoints.Contains(c) || !HasContent(c))
                    continue;
                own.RemoveChild(c);
                match.AddChild(c);
            }
        }
        foreach (var own in armorJoints)
            if (jointMap.ContainsKey(own) && own.Parent != null && !armorJoints.Contains(own.Parent))
                own.Parent.RemoveChild(own);

        var extraAnim = attachment.GetComponent<Animator>();
        if (extraAnim != null)
            attachment.RemoveComponent(extraAnim);
        if (skeletonRoot.IsLoaded && !attachment.IsLoaded)
            attachment.Load();

        if (unmatched.Count > 0)
            Console.Error.WriteLine($"[anim] AttachSkinned '{attachment.Name}' -> '{skeletonRoot.Name}': no joint(s) " +
                                    $"{string.Join(", ", unmatched)} on the character; those vertices follow the attachment's own nodes.");
        return new Report(meshes.Count, shared, remapped, unmatched);
    }

    private static Skin? FindEquivalent(List<Skin> skins, SimObject[] joints, Matrix4x4[] inverseBind)
    {
        foreach (var s in skins)
        {
            if (s.JointCount != joints.Length)
                continue;
            bool same = true;
            for (int i = 0; i < joints.Length && same; i++)
                same = ReferenceEquals(s.Joints[i], joints[i]) && NearlyEqual(s.InverseBind[i], inverseBind[i]);
            if (same)
                return s;
        }
        return null;
    }

    private static bool NearlyEqual(in Matrix4x4 a, in Matrix4x4 b)
    {
        const float e = 1e-4f;
        return MathF.Abs(a.M11 - b.M11) < e && MathF.Abs(a.M12 - b.M12) < e && MathF.Abs(a.M13 - b.M13) < e && MathF.Abs(a.M14 - b.M14) < e
            && MathF.Abs(a.M21 - b.M21) < e && MathF.Abs(a.M22 - b.M22) < e && MathF.Abs(a.M23 - b.M23) < e && MathF.Abs(a.M24 - b.M24) < e
            && MathF.Abs(a.M31 - b.M31) < e && MathF.Abs(a.M32 - b.M32) < e && MathF.Abs(a.M33 - b.M33) < e && MathF.Abs(a.M34 - b.M34) < e
            && MathF.Abs(a.M41 - b.M41) < e && MathF.Abs(a.M42 - b.M42) < e && MathF.Abs(a.M43 - b.M43) < e && MathF.Abs(a.M44 - b.M44) < e;
    }

    private static bool IsUnder(SimObject o, SimObject root)
    {
        for (var p = o; p != null; p = p.Parent)
        if (ReferenceEquals(p, root))
            return true;
        return false;
    }

    private static bool HasContent(SimObject o)
    {
        if (o.Components.Count > 0)
            return true;
        foreach (var c in o.Children)
        if (HasContent(c))
            return true;
        return false;
    }

    private static void CollectSkins(SimObject o, List<Skin> into, SimObject exclude)
    {
        if (ReferenceEquals(o, exclude))
            return;
        foreach (var c in o.Components)
            if (c is SkinnedMeshComponent s && !into.Contains(s.Skin))
                into.Add(s.Skin);
        foreach (var ch in o.Children)
            CollectSkins(ch, into, exclude);
    }

    internal static void CollectSkinned(SimObject o, List<SkinnedMeshComponent> into)
    {
        foreach (var c in o.Components)
        if (c is SkinnedMeshComponent s)
            into.Add(s);
        foreach (var ch in o.Children)
            CollectSkinned(ch, into);
    }
}

/// <summary>
/// Skin a mesh built in code (or a static model) to a skeleton built in code — the cheap way to get
/// a deforming tabard, cape, tail or tube body onto a procedural rig. Weights come from distance to
/// each bone SEGMENT (joint to its child joint), blended across the two nearest, so a vertex near
/// an elbow splits between upper arm and forearm.
///
/// <code>
/// var (mesh, skin) = SkinBuilder.Build(Mesh.Sphere(24, 16) /* scaled into place */, body,
///                                      rig["hips"]!, rig["spine"]!, rig["chest"]!);
/// body.AddComponent(new SkinnedMeshComponent(mesh, "cloth", skin));
/// </code>
/// The bind pose is the joints' pose RIGHT NOW (call it with the skeleton at rest).
/// </summary>
public static class SkinBuilder
{
    /// <param name="source">A static mesh whose vertices are in <paramref name="meshNode"/>'s space.</param>
    /// <param name="meshNode">The node that will carry the SkinnedMeshComponent.</param>
    /// <param name="joints">Joints to weight against, in palette order.</param>
    /// <param name="vertexTransform">Optional transform applied to the source vertices first (to
    /// scale/place a unit primitive), in mesh-node space.</param>
    /// <param name="falloff">Blend sharpness: higher = harder joints.</param>
    public static (Mesh mesh, Skin skin) Build(Mesh source, SimObject meshNode, SimObject[] joints,
                                               Matrix4x4? vertexTransform = null, float falloff = 4f)
    {
        if (joints.Length == 0 || joints.Length > Skin.MaxJoints)
            throw new ArgumentException($"SkinBuilder: need 1..{Skin.MaxJoints} joints, got {joints.Length}.");
        var skin = Skin.Bind(meshNode, joints);

        // Bone segments in mesh-node space: each joint to its first child among the set (or a short
        // stub along its parent direction for a leaf).
        var meshInv = Matrix4x4.Invert(Rig.WorldMatrixOf(meshNode), out var mi) ? mi : Matrix4x4.Identity;
        var heads = new Vector3[joints.Length];
        for (int i = 0; i < joints.Length; i++)
            heads[i] = Vector3.Transform(Rig.WorldPositionOf(joints[i]), meshInv);
        var tails = new Vector3[joints.Length];
        for (int i = 0; i < joints.Length; i++)
        {
            int child = Array.FindIndex(joints, j => ReferenceEquals(j.Parent, joints[i]));
            if (child >= 0)
                tails[i] = heads[child];
            else
            {
                int parent = Array.FindIndex(joints, j => ReferenceEquals(j, joints[i].Parent));
                var dir = parent >= 0 ? heads[i] - heads[parent] : Vector3.UnitY * 0.1f;
                tails[i] = heads[i] + (dir.LengthSquared() > 1e-10f ? dir * 0.5f : Vector3.UnitY * 0.05f);
            }
        }

        var src = source.VertexData;
        int n = source.VertexCount;
        int stride = source.Stride;
        var verts = new float[n * Mesh.SkinnedFloatsPerVertex];
        var xf = vertexTransform ?? Matrix4x4.Identity;
        bool hasXf = vertexTransform.HasValue;
        Span<float> d = stackalloc float[Skin.MaxJoints];
        for (int v = 0; v < n; v++)
        {
            int si = v * stride, di = v * Mesh.SkinnedFloatsPerVertex;
            var p = new Vector3(src[si], src[si + 1], src[si + 2]);
            var nrm = new Vector3(src[si + 3], src[si + 4], src[si + 5]);
            if (hasXf)
            {
                p = Vector3.Transform(p, xf);
                nrm = Vector3.TransformNormal(nrm, xf);
                if (nrm.LengthSquared() > 1e-12f)
                    nrm = Vector3.Normalize(nrm);
            }
            verts[di + 0] = p.X;
            verts[di + 1] = p.Y;
            verts[di + 2] = p.Z;
            verts[di + 3] = nrm.X;
            verts[di + 4] = nrm.Y;
            verts[di + 5] = nrm.Z;
            verts[di + 6] = src[si + 6];
            verts[di + 7] = src[si + 7];

            int b0 = 0, b1 = -1;
            for (int j = 0; j < joints.Length; j++)
            {
                d[j] = DistanceToSegment(p, heads[j], tails[j]);
                if (d[j] < d[b0])
                    b0 = j;
            }
            for (int j = 0; j < joints.Length; j++)
                if (j != b0 && (b1 < 0 || d[j] < d[b1]))
                    b1 = j;

            float w0 = 1f, w1 = 0f;
            if (b1 >= 0)
            {
                float i0 = 1f / MathF.Pow(d[b0] + 1e-3f, falloff), i1 = 1f / MathF.Pow(d[b1] + 1e-3f, falloff);
                w0 = i0 / (i0 + i1);
                w1 = 1f - w0;
            }
            verts[di + 8] = b0;
            verts[di + 9] = Math.Max(b1, 0);
            verts[di + 10] = 0;
            verts[di + 11] = 0;
            verts[di + 12] = w0;
            verts[di + 13] = w1;
            verts[di + 14] = 0;
            verts[di + 15] = 0;
        }

        Mesh mesh = source.Indices32.Length > 0
            ? new Mesh(verts, source.Indices32.ToArray(), skinned: true)
            : new Mesh(verts, source.Indices16.ToArray(), skinned: true);
        return (mesh, skin);
    }

    private static float DistanceToSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        var ab = b - a;
        float len2 = ab.LengthSquared();
        float t = len2 > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / len2, 0f, 1f) : 0f;
        return Vector3.Distance(p, a + ab * t);
    }
}

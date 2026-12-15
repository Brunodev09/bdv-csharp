using System.Numerics;

namespace BdvEngine;

/// <summary>
/// An indexed view of a joint hierarchy: every node under a root, in parent-before-child order,
/// with a name lookup and the REST pose captured when each joint was first seen.
///
/// <para>Joints are plain <see cref="SimObject"/>s, so a rig works the same over a loaded glTF
/// skeleton and over a creature assembled in code (rigid parts parented to joint objects). The
/// <see cref="Animator"/> builds one over its owner lazily; build your own with
/// <see cref="From"/> to use <see cref="Pose"/> / IK on a hierarchy that has no Animator.</para>
///
/// <para>Indices are stable: <see cref="Refresh"/> only ever appends, so bindings, masks and poses
/// built earlier stay valid.</para>
/// </summary>
public sealed class Rig
{
    private readonly List<SimObject> _joints = new();
    private readonly List<int> _parents = new();
    private readonly Dictionary<string, int> _byName = new(StringComparer.Ordinal);
    private readonly Dictionary<SimObject, int> _byObject = new(ReferenceEqualityComparer.Instance);

    internal Vector3[] RestT = Array.Empty<Vector3>();
    internal Quaternion[] RestR = Array.Empty<Quaternion>();
    internal Vector3[] RestS = Array.Empty<Vector3>();

    /// <summary>The node the rig was built from (null for a rig assembled from loose clip targets).</summary>
    public SimObject? Root
    {
        get;
    }

    /// <summary>Bumped whenever joints are added or the rest pose is recaptured.</summary>
    public int Version
    {
        get; private set;
    }

    public int Count => _joints.Count;

    public Rig(SimObject? root)
    {
        Root = root;
        if (root != null)
            Refresh();
    }

    /// <summary>Rig over <paramref name="root"/> and everything below it.</summary>
    public static Rig From(SimObject root) => new(root);

    /// <summary>Rescan the hierarchy and append any nodes added since (an attached weapon, a child
    /// spawned at runtime). Existing indices and rest poses are untouched.</summary>
    public void Refresh()
    {
        if (Root == null)
            return;
        int before = _joints.Count;
        Scan(Root);
        if (_joints.Count != before)
            Version++;
    }

    private void Scan(SimObject o)
    {
        if (!_byObject.ContainsKey(o))
            Append(o);
        var ch = o.Children;
        for (int i = 0; i < ch.Count; i++)
            Scan(ch[i]);
    }

    /// <summary>Add one node that lives outside the scanned hierarchy (a clip target). Returns its index.</summary>
    internal int Add(SimObject o)
    {
        if (_byObject.TryGetValue(o, out int existing))
            return existing;
        int i = Append(o);
        Version++;
        return i;
    }

    private int Append(SimObject o)
    {
        int i = _joints.Count;
        _joints.Add(o);
        int parent = o.Parent != null && _byObject.TryGetValue(o.Parent, out int p) ? p : -1;
        _parents.Add(parent);
        _byObject[o] = i;
        _byName.TryAdd(o.Name, i);   // first wins: duplicate names resolve to the shallower node

        if (RestT.Length <= i)
        {
            int cap = Math.Max(8, RestT.Length * 2);
            while (cap <= i)
                cap *= 2;
            Array.Resize(ref RestT, cap);
            Array.Resize(ref RestR, cap);
            Array.Resize(ref RestS, cap);
        }
        var t = o.Transform;
        RestT[i] = t.Position;
        RestR[i] = LocalRotation(t);
        RestS[i] = t.Scale;
        return i;
    }

    public SimObject this[int index] => _joints[index];

    /// <summary>Joint by name, or null.</summary>
    public SimObject? this[string name] { get { int i = IndexOf(name); return i >= 0 ? _joints[i] : null; } }

    public SimObject? Find(string name) => this[name];

    /// <summary>Parent index, or -1 for the root (or a joint whose parent is outside the rig).</summary>
    public int ParentOf(int index) => _parents[index];

    public string NameOf(int index) => _joints[index].Name;

    public int IndexOf(SimObject joint) => _byObject.TryGetValue(joint, out int i) ? i : -1;

    /// <summary>Index of a joint by name, or -1. Exact match first, then case-insensitive, then
    /// ignoring an exporter namespace (<c>"mixamorig:Spine"</c> answers to <c>"Spine"</c>).</summary>
    public int IndexOf(string name)
    {
        if (_byName.TryGetValue(name, out int i))
            return i;
        for (int k = 0; k < _joints.Count; k++)
            if (string.Equals(_joints[k].Name, name, StringComparison.OrdinalIgnoreCase))
                return k;
        for (int k = 0; k < _joints.Count; k++)
            if (string.Equals(StripNamespace(_joints[k].Name), StripNamespace(name), StringComparison.OrdinalIgnoreCase))
                return k;
        return -1;
    }

    private static string StripNamespace(string n)
    {
        int c = Math.Max(n.LastIndexOf(':'), n.LastIndexOf('|'));
        return c >= 0 ? n[(c + 1)..] : n;
    }

    /// <summary>True when <paramref name="joint"/> is <paramref name="ancestor"/> or below it.</summary>
    public bool IsInSubtree(int joint, int ancestor)
    {
        for (int j = joint; j >= 0; j = _parents[j])
            if (j == ancestor)
                return true;
        return false;
    }

    public Vector3 RestPosition(int i) => RestT[i];
    public Quaternion RestRotation(int i) => RestR[i];
    public Vector3 RestScale(int i) => RestS[i];

    /// <summary>Take the CURRENT local transforms as the rest pose (what masks' "remainder", additive
    /// "rest" references and rest-relative clips are measured from).</summary>
    public void CaptureRest()
    {
        for (int i = 0; i < _joints.Count; i++)
        {
            var t = _joints[i].Transform;
            RestT[i] = t.Position;
            RestR[i] = LocalRotation(t);
            RestS[i] = t.Scale;
        }
        Version++;
    }

    /// <summary>Put every joint back to its rest pose.</summary>
    public void ResetToRest()
    {
        for (int i = 0; i < _joints.Count; i++)
        {
            var t = _joints[i].Transform;
            t.Position = RestT[i];
            t.Orientation = RestR[i];
            t.UseOrientation = true;
            t.Scale = RestS[i];
        }
    }

    // ───────────────────────────────────────────────────────────── transform helpers

    /// <summary>A transform's local rotation as a quaternion, whichever path it is on. Matches
    /// <see cref="Transform.GetMatrix"/>: Euler angles apply X, then Y, then Z.</summary>
    public static Quaternion LocalRotation(Transform t)
        => t.UseOrientation ? t.Orientation : EulerRadians(t.Rotation.X, t.Rotation.Y, t.Rotation.Z);

    /// <summary>Euler (radians, X then Y then Z about the parent's axes — the engine's convention) → quaternion.</summary>
    public static Quaternion EulerRadians(float x, float y, float z)
        => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, z)
         * Quaternion.CreateFromAxisAngle(Vector3.UnitY, y)
         * Quaternion.CreateFromAxisAngle(Vector3.UnitX, x);

    /// <summary>Euler in DEGREES → quaternion (X, then Y, then Z).</summary>
    public static Quaternion Euler(float xDeg, float yDeg, float zDeg)
        => EulerRadians(xDeg * Deg2Rad, yDeg * Deg2Rad, zDeg * Deg2Rad);

    internal const float Deg2Rad = MathF.PI / 180f;

    /// <summary>World matrix computed NOW from the transforms up the parent chain — not the matrix
    /// baked during the last scene walk. This is what IK and look-at read, because inside an update
    /// the baked matrices are one step behind whatever the animator just wrote.</summary>
    public static Matrix4x4 WorldMatrixOf(SimObject? o)
    {
        if (o == null)
            return Matrix4x4.Identity;
        var m = o.Transform.GetMatrix();
        for (var p = o.Parent; p != null; p = p.Parent)
            m *= p.Transform.GetMatrix();
        return m;
    }

    /// <summary>Rotation part of a (uniformly or non-uniformly scaled, unsheared) matrix.</summary>
    public static Quaternion RotationOf(in Matrix4x4 m)
    {
        var x = Vector3.Normalize(new Vector3(m.M11, m.M12, m.M13));
        var y = Vector3.Normalize(new Vector3(m.M21, m.M22, m.M23));
        var z = Vector3.Normalize(new Vector3(m.M31, m.M32, m.M33));
        var r = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(r));
    }

    public static Vector3 WorldPositionOf(SimObject o) => WorldMatrixOf(o).Translation;
    public static Quaternion WorldRotationOf(SimObject o) => RotationOf(WorldMatrixOf(o));

    /// <summary>Set a node's LOCAL rotation so that its WORLD rotation becomes <paramref name="world"/>.</summary>
    public static void SetWorldRotation(SimObject o, Quaternion world)
    {
        var parent = o.Parent != null ? RotationOf(WorldMatrixOf(o.Parent)) : Quaternion.Identity;
        o.Transform.Orientation = Quaternion.Normalize(Quaternion.Inverse(parent) * world);
        o.Transform.UseOrientation = true;
    }

    /// <summary>Move a node so its WORLD position becomes <paramref name="world"/>.</summary>
    public static void SetWorldPosition(SimObject o, Vector3 world)
    {
        if (o.Parent == null)
        {
            o.Transform.Position = world;
            return;
        }
        if (Matrix4x4.Invert(WorldMatrixOf(o.Parent), out var inv))
            o.Transform.Position = Vector3.Transform(world, inv);
    }
}

/// <summary>
/// A snapshot of local joint transforms for one <see cref="Rig"/> — capture it, blend two, edit a
/// joint by name, write it back. Arrays are indexed by rig joint index and allocated once.
///
/// <code>
/// var guard = anim.CapturePose();             // freeze the current frame
/// pose.Rotate("spine", x: 20);                // rest-relative, degrees
/// Pose.Blend(a, b, 0.3f, into: mixed);
/// mixed.Apply(weight: 0.5f, mask: JointMask.Subtree("spine"));
/// var clip = guard.ToClip("Guard");           // a one-frame clip the mixer can play / fade
/// </code>
/// </summary>
public sealed class Pose
{
    public Rig Rig
    {
        get;
    }
    public Vector3[] Positions;
    public Quaternion[] Rotations;
    public Vector3[] Scales;

    /// <summary>A pose at the rig's rest.</summary>
    public Pose(Rig rig)
    {
        Rig = rig;
        Positions = new Vector3[rig.Count];
        Rotations = new Quaternion[rig.Count];
        Scales = new Vector3[rig.Count];
        SetToRest();
    }

    public int Count => Rotations.Length;

    /// <summary>A new pose holding the joints' current local transforms.</summary>
    public static Pose Capture(Rig rig)
    {
        var p = new Pose(rig);
        p.CaptureCurrent();
        return p;
    }

    private void Ensure()
    {
        if (Rotations.Length >= Rig.Count)
            return;
        int old = Rotations.Length;
        Array.Resize(ref Positions, Rig.Count);
        Array.Resize(ref Rotations, Rig.Count);
        Array.Resize(ref Scales, Rig.Count);
        for (int i = old; i < Rig.Count; i++)
        {
            Positions[i] = Rig.RestT[i];
            Rotations[i] = Rig.RestR[i];
            Scales[i] = Rig.RestS[i];
        }
    }

    /// <summary>Read the joints' current local transforms into this pose.</summary>
    public Pose CaptureCurrent()
    {
        Ensure();
        for (int i = 0; i < Rig.Count; i++)
        {
            var t = Rig[i].Transform;
            Positions[i] = t.Position;
            Rotations[i] = Rig.LocalRotation(t);
            Scales[i] = t.Scale;
        }
        return this;
    }

    public Pose SetToRest()
    {
        Ensure();
        for (int i = 0; i < Rig.Count; i++)
        {
            Positions[i] = Rig.RestT[i];
            Rotations[i] = Rig.RestR[i];
            Scales[i] = Rig.RestS[i];
        }
        return this;
    }

    public Pose CopyFrom(Pose other)
    {
        Ensure();
        int n = Math.Min(Count, other.Count);
        Array.Copy(other.Positions, Positions, n);
        Array.Copy(other.Rotations, Rotations, n);
        Array.Copy(other.Scales, Scales, n);
        return this;
    }

    /// <summary>Write the pose into the joints. <paramref name="weight"/> &lt; 1 (or a mask) blends
    /// from what the joints currently hold.</summary>
    public void Apply(float weight = 1f, JointMask? mask = null)
    {
        Ensure();
        float[]? m = mask?.Resolve(Rig);
        for (int i = 0; i < Rig.Count; i++)
        {
            float w = weight * (m != null ? m[i] : 1f);
            if (w <= 0f)
                continue;
            var t = Rig[i].Transform;
            if (w >= 1f)
            {
                t.Position = Positions[i];
                t.Orientation = Rotations[i];
                t.Scale = Scales[i];
            }
            else
            {
                t.Position = Vector3.Lerp(t.Position, Positions[i], w);
                t.Orientation = Quaternion.Slerp(Rig.LocalRotation(t), Rotations[i], w);
                t.Scale = Vector3.Lerp(t.Scale, Scales[i], w);
            }
            t.UseOrientation = true;
        }
    }

    /// <summary><paramref name="into"/> = a blended toward b by t (0 = a, 1 = b). All three may alias.</summary>
    public static void Blend(Pose a, Pose b, float t, Pose into)
    {
        into.Ensure();
        int n = Math.Min(into.Count, Math.Min(a.Count, b.Count));
        for (int i = 0; i < n; i++)
        {
            into.Positions[i] = Vector3.Lerp(a.Positions[i], b.Positions[i], t);
            into.Rotations[i] = Quaternion.Slerp(a.Rotations[i], b.Rotations[i], t);
            into.Scales[i] = Vector3.Lerp(a.Scales[i], b.Scales[i], t);
        }
    }

    private int Idx(string joint)
    {
        Ensure();
        int i = Rig.IndexOf(joint);
        if (i < 0)
            throw new KeyNotFoundException($"Pose: no joint '{joint}' in rig over '{Rig.Root?.Name}'.");
        return i;
    }

    public Quaternion GetRotation(string joint) => Rotations[Idx(joint)];
    public Vector3 GetPosition(string joint) => Positions[Idx(joint)];

    /// <summary>Set an ABSOLUTE local rotation.</summary>
    public Pose SetRotation(string joint, Quaternion local)
    {
        Rotations[Idx(joint)] = local;
        return this;
    }

    /// <summary>Set an ABSOLUTE local position.</summary>
    public Pose SetPosition(string joint, Vector3 local)
    {
        Positions[Idx(joint)] = local;
        return this;
    }

    /// <summary>Rotate a joint FROM ITS REST pose by Euler degrees (X, then Y, then Z) — the same
    /// convention as <see cref="ClipBuilder"/> keys.</summary>
    public Pose Rotate(string joint, float x = 0f, float y = 0f, float z = 0f)
    {
        int i = Idx(joint);
        Rotations[i] = Rig.RestR[i] * Rig.Euler(x, y, z);
        return this;
    }

    /// <summary>Offset a joint from its rest position.</summary>
    public Pose Offset(string joint, Vector3 offset)
    {
        int i = Idx(joint);
        Positions[i] = Rig.RestT[i] + offset;
        return this;
    }

    /// <summary>A one-key clip holding this pose (absolute values) for every joint that differs from
    /// rest — so the mixer can fade into it, mask it, layer it like any other clip.</summary>
    public AnimationClip ToClip(string name, float duration = 0f)
    {
        Ensure();
        var channels = new List<AnimationChannel>();
        var times = new[] { 0f };
        for (int i = 0; i < Rig.Count; i++)
        {
            var jn = Rig.NameOf(i);
            if (Vector3.DistanceSquared(Positions[i], Rig.RestT[i]) > 1e-12f)
                channels.Add(new AnimationChannel(jn, AnimationPath.Translation,
                    new AnimationSampler(times, new[] { Positions[i].X, Positions[i].Y, Positions[i].Z }, 3, Interpolation.Step)));
            if (MathF.Abs(Quaternion.Dot(Rotations[i], Rig.RestR[i])) < 1f - 1e-7f)
                channels.Add(new AnimationChannel(jn, AnimationPath.Rotation,
                    new AnimationSampler(times, new[] { Rotations[i].X, Rotations[i].Y, Rotations[i].Z, Rotations[i].W }, 4, Interpolation.Step)));
            if (Vector3.DistanceSquared(Scales[i], Rig.RestS[i]) > 1e-12f)
                channels.Add(new AnimationChannel(jn, AnimationPath.Scale,
                    new AnimationSampler(times, new[] { Scales[i].X, Scales[i].Y, Scales[i].Z }, 3, Interpolation.Step)));
        }
        return new AnimationClip(name, channels, duration);
    }
}

/// <summary>
/// Per-joint layer weights: which joints a layer may touch, and how much. Built from names, so one
/// mask works on every character that shares joint names; resolved against a rig on first use.
///
/// <code>
/// JointMask.Subtree("spine")                       // spine and everything below it (upper body)
/// JointMask.Joints("head", "neck")                 // just those
/// JointMask.All().Except("spine")                  // everything but the upper body
/// JointMask.Subtree("spine").Set("spine", 0.3f)    // soft edge: spine only partly overridden
/// </code>
/// Rules apply in order; a later rule overrides an earlier one for the joints it covers.
/// </summary>
public sealed class JointMask
{
    private readonly List<(string? Name, bool Subtree, float Weight)> _rules = new();

    // One mask object is routinely shared by every character in a scene, so resolved weights are
    // cached PER RIG rather than in a single slot that would thrash (and reallocate) as fifty
    // animators took turns resolving it.
    private sealed class Cache
    {
        public int RigVersion = -1; public int MaskVersion = -1; public float[] Weights = Array.Empty<float>();
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Rig, Cache> _cache = new();

    /// <summary>Bumped whenever a rule is added.</summary>
    public int Version
    {
        get; private set;
    }

    /// <summary>Every joint at weight 1.</summary>
    public static JointMask All() => new JointMask().Add(null, true, 1f);

    /// <summary><paramref name="roots"/> and every joint below them.</summary>
    public static JointMask Subtree(params string[] roots)
    {
        var m = new JointMask();
        foreach (var r in roots)
            m.Add(r, true, 1f);
        return m;
    }

    /// <summary>Exactly these joints, nothing below them.</summary>
    public static JointMask Joints(params string[] names)
    {
        var m = new JointMask();
        foreach (var n in names)
            m.Add(n, false, 1f);
        return m;
    }

    /// <summary>Add a joint (and by default its subtree) at weight 1.</summary>
    public JointMask Include(string joint, bool subtree = true) => Add(joint, subtree, 1f);

    /// <summary>Remove a joint (and by default its subtree).</summary>
    public JointMask Except(string joint, bool subtree = true) => Add(joint, subtree, 0f);

    /// <summary>Give a joint (only that joint, unless <paramref name="subtree"/>) a partial weight.</summary>
    public JointMask Set(string joint, float weight, bool subtree = false) => Add(joint, subtree, weight);

    private JointMask Add(string? name, bool subtree, float w)
    {
        _rules.Add((name, subtree, Math.Clamp(w, 0f, 1f)));
        Version++;
        return this;
    }

    /// <summary>Weight per joint index for <paramref name="rig"/>. Cached per rig; recomputed only
    /// when the rig grows or the rules change.</summary>
    public float[] Resolve(Rig rig)
    {
        var c = _cache.GetValue(rig, _ => new Cache());
        if (c.RigVersion == rig.Version && c.MaskVersion == Version)
            return c.Weights;
        c.RigVersion = rig.Version;
        c.MaskVersion = Version;
        if (c.Weights.Length != rig.Count)
            c.Weights = new float[rig.Count];
        var weights = c.Weights;
        Array.Clear(weights);

        foreach (var (name, subtree, w) in _rules)
        {
            if (name == null)
            {
                Array.Fill(weights, w);
                continue;
            }
            int root = rig.IndexOf(name);
            if (root < 0)
            {
                Console.Error.WriteLine($"[anim] mask: no joint '{name}' under '{rig.Root?.Name}' — rule ignored.");
                continue;
            }
            if (!subtree)
            {
                weights[root] = w;
                continue;
            }
            for (int j = 0; j < rig.Count; j++)
                if (rig.IsInSubtree(j, root))
                    weights[j] = w;
        }
        return weights;
    }

    /// <summary>Weight of one joint by name (resolving against <paramref name="rig"/>).</summary>
    public float WeightOf(Rig rig, string joint)
    {
        int i = rig.IndexOf(joint);
        return i < 0 ? 0f : Resolve(rig)[i];
    }
}

using System.Numerics;

namespace BdvEngine;

/// <summary>Which part of a node's transform a channel drives.</summary>
public enum AnimationPath
{
    Translation, Rotation, Scale
}

/// <summary>Keyframe interpolation.
/// <list type="bullet">
/// <item><c>Linear</c> — lerp / slerp between keys (glTF LINEAR).</item>
/// <item><c>Step</c> — hold each key until the next (glTF STEP).</item>
/// <item><c>CubicSpline</c> — glTF CUBICSPLINE. Sampled as a true Hermite curve when the sampler
/// carries the in/out tangents (3 values per key); the loader currently strips them, in which case
/// it degrades to LINEAR, exactly as before.</item>
/// <item><c>Cubic</c> — smooth curve THROUGH the keys (Catmull-Rom style tangents, zero slope at the
/// ends, wrapped when the first and last keys match so loops stay smooth). The one to use for
/// code-authored clips.</item>
/// </list></summary>
public enum Interpolation
{
    Linear, Step, CubicSpline, Cubic
}

/// <summary>
/// A keyframe track: sorted times and the values at those times, flattened. Vec3 tracks have 3
/// components per key, quaternion tracks 4.
/// </summary>
public sealed class AnimationSampler
{
    public readonly float[] Times;
    public readonly float[] Values;
    public readonly int Components;
    public readonly Interpolation Mode;

    // glTF CUBICSPLINE stores (inTangent, value, outTangent) per key. When present we honour them.
    private readonly bool _hasTangents;
    // Cubic: first and last keys equal -> treat the track as a cycle when computing end tangents.
    private readonly bool _cyclic;

    public AnimationSampler(float[] times, float[] values, int components, Interpolation mode)
    {
        Times = times;
        Values = values;
        Components = components;
        Mode = mode;
        _hasTangents = mode == Interpolation.CubicSpline && times.Length > 0
                       && values.Length == times.Length * components * 3;
        if (mode == Interpolation.Cubic && times.Length >= 3)
        {
            bool same = true;
            int last = (times.Length - 1) * components;
            for (int c = 0; c < components && same; c++)
                same = MathF.Abs(values[c] - values[last + c]) < 1e-5f;
            // q and -q are the same rotation: a quaternion loop may close on the negated key.
            if (!same && components == 4)
            {
                same = true;
                for (int c = 0; c < 4 && same; c++)
                    same = MathF.Abs(values[c] + values[last + c]) < 1e-5f;
            }
            _cyclic = same;
        }
    }

    public float Duration => Times.Length == 0 ? 0f : Times[^1];

    /// <summary>Number of keys.</summary>
    public int KeyCount => Times.Length;

    /// <summary>Find the key pair bracketing <paramref name="t"/> and the 0..1 blend between them.
    /// Clamps at both ends — a clip shorter than the one driving it holds its last pose rather than
    /// snapping back.</summary>
    private void Bracket(float t, out int k0, out int k1, out float f)
    {
        int n = Times.Length;
        if (n == 0)
        {
            k0 = k1 = 0;
            f = 0f;
            return;
        }
        if (t <= Times[0])
        {
            k0 = k1 = 0;
            f = 0f;
            return;
        }
        if (t >= Times[n - 1])
        {
            k0 = k1 = n - 1;
            f = 0f;
            return;
        }

        // Binary search: clips can carry hundreds of keys and this runs per channel per frame.
        int lo = 0, hi = n - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (Times[mid] <= t)
                lo = mid;
            else
                hi = mid;
        }
        k0 = lo;
        k1 = hi;
        float span = Times[k1] - Times[k0];
        f = span > 1e-9f ? (t - Times[k0]) / span : 0f;
        if (Mode == Interpolation.Step)
            f = 0f;
    }

    // Offset of key k's VALUE (skips the in-tangent when tangents are stored).
    private int ValueOffset(int k) => _hasTangents ? (k * 3 + 1) * Components : k * Components;

    private Vector3 V3(int k)
    {
        int o = ValueOffset(k);
        return new Vector3(Values[o], Values[o + 1], Values[o + 2]);
    }
    private Quaternion Q(int k)
    {
        int o = ValueOffset(k);
        return new Quaternion(Values[o], Values[o + 1], Values[o + 2], Values[o + 3]);
    }

    public Vector3 SampleVec3(float t)
    {
        if (Times.Length == 0)
            return Vector3.Zero;
        Bracket(t, out int k0, out int k1, out float f);
        var a = V3(k0);
        if (k0 == k1 || f <= 0f)
            return a;
        var b = V3(k1);
        switch (Mode)
        {
            case Interpolation.CubicSpline when _hasTangents:
                {
                    float dt = Times[k1] - Times[k0];
                    int o0 = (k0 * 3 + 2) * Components, o1 = (k1 * 3) * Components;
                    var m0 = new Vector3(Values[o0], Values[o0 + 1], Values[o0 + 2]) * dt;   // out-tangent of k0
                    var m1 = new Vector3(Values[o1], Values[o1 + 1], Values[o1 + 2]) * dt;   // in-tangent of k1
                    Hermite(f, out float h00, out float h10, out float h01, out float h11);
                    return a * h00 + m0 * h10 + b * h01 + m1 * h11;
                }
            case Interpolation.Cubic:
                {
                    float dt = Times[k1] - Times[k0];
                    var m0 = TangentV3(k0) * dt;
                    var m1 = TangentV3(k1) * dt;
                    Hermite(f, out float h00, out float h10, out float h01, out float h11);
                    return a * h00 + m0 * h10 + b * h01 + m1 * h11;
                }
            default:
                return Vector3.Lerp(a, b, f);
        }
    }

    public Quaternion SampleQuaternion(float t)
    {
        if (Times.Length == 0)
            return Quaternion.Identity;
        Bracket(t, out int k0, out int k1, out float f);
        var a = Q(k0);
        if (k0 == k1 || f <= 0f)
            return Quaternion.Normalize(a);
        var b = Q(k1);
        switch (Mode)
        {
            case Interpolation.CubicSpline when _hasTangents:
                {
                    float dt = Times[k1] - Times[k0];
                    int o0 = (k0 * 3 + 2) * 4, o1 = (k1 * 3) * 4;
                    var m0 = new Vector4(Values[o0], Values[o0 + 1], Values[o0 + 2], Values[o0 + 3]) * dt;
                    var m1 = new Vector4(Values[o1], Values[o1 + 1], Values[o1 + 2], Values[o1 + 3]) * dt;
                    Hermite(f, out float h00, out float h10, out float h01, out float h11);
                    var r = ToV4(a) * h00 + m0 * h10 + ToV4(b) * h01 + m1 * h11;
                    return Quaternion.Normalize(new Quaternion(r.X, r.Y, r.Z, r.W));
                }
            case Interpolation.Cubic:
                {
                    // Componentwise Hermite on sign-aligned neighbours, then renormalise. Within a few
                    // tenths of a degree of SQUAD for animation-sized steps, and branch-free.
                    var va = ToV4(a);
                    var vb = Align(ToV4(b), va);
                    float dt = Times[k1] - Times[k0];
                    var m0 = TangentQ(k0, va) * dt;
                    var m1 = TangentQ(k1, vb) * dt;
                    Hermite(f, out float h00, out float h10, out float h01, out float h11);
                    var r = va * h00 + m0 * h10 + vb * h01 + m1 * h11;
                    return Quaternion.Normalize(new Quaternion(r.X, r.Y, r.Z, r.W));
                }
            default:
                // Slerp, not Lerp: rotations that lerp componentwise slide off the unit sphere and
                // the limb visibly shortens through the middle of a large rotation.
                return Quaternion.Slerp(a, b, f);
        }
    }

    /// <summary>[wyrdmark-assets] Sample all <see cref="Components"/> values at <paramref name="t"/> into <paramref name="dst"/>
    /// (morph weights: N per key). Linear / step / glTF cubic spline; allocation-free.</summary>
    public void SampleInto(float t, Span<float> dst)
    {
        int c = Math.Min(Components, dst.Length);
        if (Times.Length == 0)
        {
            dst[..c].Clear();
            return;
        }
        Bracket(t, out int k0, out int k1, out float f);
        int o0 = ValueOffset(k0), o1 = ValueOffset(k1);
        if (k0 == k1 || f <= 0f)
        {
            for (int i = 0; i < c; i++)
                dst[i] = Values[o0 + i];
            return;
        }
        if (Mode == Interpolation.CubicSpline && _hasTangents)
        {
            float dt = Times[k1] - Times[k0];
            int m0 = (k0 * 3 + 2) * Components, m1 = (k1 * 3) * Components;
            Hermite(f, out float h00, out float h10, out float h01, out float h11);
            for (int i = 0; i < c; i++)
                dst[i] = Values[o0 + i] * h00 + Values[m0 + i] * dt * h10 + Values[o1 + i] * h01 + Values[m1 + i] * dt * h11;
            return;
        }
        for (int i = 0; i < c; i++)
            dst[i] = Values[o0 + i] + (Values[o1 + i] - Values[o0 + i]) * f;
    }

    private static void Hermite(float s, out float h00, out float h10, out float h01, out float h11)
    {
        float s2 = s * s, s3 = s2 * s;
        h00 = 2 * s3 - 3 * s2 + 1;
        h10 = s3 - 2 * s2 + s;
        h01 = -2 * s3 + 3 * s2;
        h11 = s3 - s2;
    }

    private static Vector4 ToV4(Quaternion q) => new(q.X, q.Y, q.Z, q.W);
    private static Vector4 Align(Vector4 v, Vector4 reference) => Vector4.Dot(v, reference) < 0f ? -v : v;

    // Finite-difference slope (units per second) at key k: central difference inside the track,
    // wrapped for cyclic tracks, zero at open ends (the curve eases into its first/last key).
    private bool Neighbours(int k, out int kp, out float tp, out int kn, out float tn)
    {
        int n = Times.Length;
        kp = k - 1;
        kn = k + 1;
        tp = kp >= 0 ? Times[kp] : 0f;
        tn = kn < n ? Times[kn] : 0f;
        if (kp < 0 || kn >= n)
        {
            if (!_cyclic)
                return false;
            float period = Times[n - 1] - Times[0];
            if (kp < 0)
            {
                kp = n - 2;
                tp = Times[kp] - period;
            }
            if (kn >= n)
            {
                kn = 1;
                tn = Times[kn] + period;
            }
        }
        return tn - tp > 1e-9f;
    }

    private Vector3 TangentV3(int k)
    {
        if (!Neighbours(k, out int kp, out float tp, out int kn, out float tn))
            return Vector3.Zero;
        return (V3(kn) - V3(kp)) / (tn - tp);
    }

    private Vector4 TangentQ(int k, Vector4 at)
    {
        if (!Neighbours(k, out int kp, out float tp, out int kn, out float tn))
            return Vector4.Zero;
        return (Align(ToV4(Q(kn)), at) - Align(ToV4(Q(kp)), at)) / (tn - tp);
    }
}

/// <summary>One sampler bound to one joint's transform channel.
///
/// <para>A channel names its joint two ways: <see cref="Target"/>, the exact node it was loaded for
/// (glTF clips), and <see cref="JointName"/>. The <see cref="Animator"/> binds by node when the node
/// belongs to its skeleton and by NAME otherwise — which is what lets a clip loaded with one
/// character drive another exported against the same joint names, and what code-authored clips
/// (which have no nodes at all) rely on.</para></summary>
public sealed class AnimationChannel
{
    /// <summary>The node this channel was built for, or null for a name-only (code-authored /
    /// retargeted) channel.</summary>
    public readonly SimObject? Target;
    public readonly string JointName;
    public readonly AnimationPath Path;
    public readonly AnimationSampler Sampler;

    public AnimationChannel(SimObject target, AnimationPath path, AnimationSampler sampler)
    {
        Target = target;
        JointName = target.Name;
        Path = path;
        Sampler = sampler;
    }

    public AnimationChannel(string jointName, AnimationPath path, AnimationSampler sampler)
    {
        Target = null;
        JointName = jointName;
        Path = path;
        Sampler = sampler;
    }
}

/// <summary>[wyrdmark-assets] One glTF <c>weights</c> channel: the morph weights of a node (its <see cref="MorphTargets"/>),
/// <see cref="AnimationSampler.Components"/> values per key.</summary>
public sealed class MorphChannel
{
    public readonly SimObject? Target;
    public readonly string NodeName;
    public readonly AnimationSampler Sampler;
    public MorphChannel(SimObject? target, string nodeName, AnimationSampler sampler)
    {
        Target = target;
        NodeName = nodeName;
        Sampler = sampler;
    }
}

/// <summary>
/// A named set of channels — one glTF animation ("Walk", "Idle"), or one built in code with
/// <see cref="ClipBuilder"/>. Clips do not own a playhead; an <see cref="AnimationAction"/> does, so
/// the same clip can drive several characters at once.
///
/// <para><b>Markers</b> are named times in the clip (<c>"windupEnd"</c>, <c>"footDown"</c>). They
/// fire events as the playhead crosses them, and they are what time-warped playback
/// (<see cref="AnimationAction.SetTiming(PhaseTiming)"/>) pins to gameplay durations.</para>
/// </summary>
public sealed partial class AnimationClip
{
    public readonly string Name;
    public readonly List<AnimationChannel> Channels;

    /// <summary>Clip length in seconds: the longest channel, unless given explicitly.</summary>
    public readonly float Duration;

    /// <summary>True when key values are OFFSETS from each joint's rest pose rather than absolute
    /// local transforms: rotation = rest * key, position = rest + key, scale = rest * key. Clips built
    /// with <see cref="ClipBuilder"/> are rest-relative by default, which is what makes "rotate the
    /// elbow 40 degrees" mean the same thing on any skeleton. glTF clips are absolute.</summary>
    public readonly bool RestRelative;

    /// <summary>[wyrdmark-assets] Morph-weight channels (glTF <c>weights</c>); the <see cref="Animator"/> writes them into the target
    /// nodes' <see cref="MorphTargets"/>. Kept apart from <see cref="Channels"/> (joint transforms).</summary>
    public readonly List<MorphChannel> MorphChannels;

    /// <summary>[wyrdmark-assets] Bytes of key data (times + values) this clip holds.</summary>
    public long KeyBytes
    {
        get
        {
            long b = 0;
            foreach (var c in Channels)
                b += (c.Sampler.Times.Length + c.Sampler.Values.Length) * 4L;
            foreach (var c in MorphChannels)
                b += (c.Sampler.Times.Length + c.Sampler.Values.Length) * 4L;
            return b;
        }
    }

    private readonly Dictionary<string, float> _markers = new(StringComparer.OrdinalIgnoreCase);
    // [wyrdmark-assets] repeated occurrences of a marker name (glTF extras.markers lists: "step" twice per cycle) beyond the
    // first, which stays in _markers (TryGetMarker, time warps); events fire for every occurrence
    private readonly List<(string Name, float Time)> _repeats = new();
    // Sorted snapshot of the markers, rebuilt when they change, so event detection walks two
    // arrays instead of enumerating a dictionary every frame.
    private string[] _markerNames = Array.Empty<string>();
    private float[] _markerTimes = Array.Empty<float>();

    /// <summary>Bumped on every marker change; actions cache marker-derived timing against it.</summary>
    internal int MarkerVersion
    {
        get; private set;
    }

    public AnimationClip(string name, List<AnimationChannel> channels) : this(name, channels, -1f) { }

    /// <param name="duration">Explicit length; negative = the longest channel.</param>
    /// <param name="restRelative">See <see cref="RestRelative"/>.</param>
    public AnimationClip(string name, List<AnimationChannel> channels, float duration, bool restRelative = false)
        : this(name, channels, null, duration, restRelative) { }

    /// <summary>[wyrdmark-assets] A clip with morph-weight channels too.</summary>
    public AnimationClip(string name, List<AnimationChannel> channels, List<MorphChannel>? morphChannels, float duration = -1f, bool restRelative = false)
    {
        Name = name;
        Channels = channels;
        MorphChannels = morphChannels ?? new List<MorphChannel>();
        RestRelative = restRelative;
        float d = 0f;
        foreach (var c in channels)
            d = MathF.Max(d, c.Sampler.Duration);
        foreach (var c in MorphChannels)
            d = MathF.Max(d, c.Sampler.Duration);
        Duration = duration >= 0f ? duration : d;
    }

    /// <summary>Named times, in clip seconds.</summary>
    public IReadOnlyDictionary<string, float> Markers => _markers;

    /// <summary>Add or move a marker. Fluent: <c>clip.Mark("windupEnd", 0.35f).Mark("activeEnd", 0.5f)</c>.</summary>
    public AnimationClip Mark(string name, float time)
    {
        _markers[name] = Math.Clamp(time, 0f, MathF.Max(Duration, 0f));
        _repeats.RemoveAll(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));   // [wyrdmark-assets]
        RebuildMarkerArrays();
        return this;
    }

    /// <summary>[wyrdmark-assets] Add one more occurrence of a marker: repeated names are kept (a <c>step</c> event twice per walk
    /// cycle), each fires its event. The earliest occurrence is the one <see cref="TryGetMarker"/> / time warps use.</summary>
    public AnimationClip AddMarker(string name, float time)
    {
        float t = Math.Clamp(time, 0f, MathF.Max(Duration, 0f));
        if (!_markers.TryGetValue(name, out var first))
            _markers[name] = t;
        else if (t < first)
        {
            _repeats.Add((name, first));
            _markers[name] = t;
        }
        else
            _repeats.Add((name, t));
        RebuildMarkerArrays();
        return this;
    }

    /// <summary>[wyrdmark-assets] Every marker occurrence (repeats included), in time order.</summary>
    public IReadOnlyList<(string Name, float Time)> MarkerList
    {
        get
        {
            var r = new (string, float)[_markerNames.Length];
            for (int i = 0; i < r.Length; i++)
                r[i] = (_markerNames[i], _markerTimes[i]);
            return r;
        }
    }

    public bool RemoveMarker(string name)
    {
        if (!_markers.Remove(name))
            return false;
        _repeats.RemoveAll(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));   // [wyrdmark-assets]
        RebuildMarkerArrays();
        return true;
    }

    public bool TryGetMarker(string name, out float time) => _markers.TryGetValue(name, out time);

    internal string[] MarkerNameArray => _markerNames;
    internal float[] MarkerTimeArray => _markerTimes;

    private void RebuildMarkerArrays()
    {
        // [wyrdmark-assets] first occurrences + repeats, stable by time
        var pairs = _markers.Select(p => (p.Key, p.Value)).Concat(_repeats.Select(r => (r.Name, r.Time))).OrderBy(p => p.Item2).ToArray();
        _markerNames = pairs.Select(p => p.Item1).ToArray();
        _markerTimes = pairs.Select(p => p.Item2).ToArray();
        MarkerVersion++;
    }

    /// <summary>Write this clip's pose at <paramref name="time"/> straight into the target nodes.
    /// Direct and unmixed — the <see cref="Animator"/> does not use it. Only channels bound to a
    /// node are written, and values are taken as absolute (no rest-relative composition).</summary>
    public void Apply(float time)
    {
        foreach (var ch in Channels)
        {
            if (ch.Target == null)
                continue;
            var tr = ch.Target.Transform;
            switch (ch.Path)
            {
                case AnimationPath.Translation:
                    tr.Position = ch.Sampler.SampleVec3(time);
                    break;
                case AnimationPath.Scale:
                    tr.Scale = ch.Sampler.SampleVec3(time);
                    break;
                case AnimationPath.Rotation:
                    tr.Orientation = ch.Sampler.SampleQuaternion(time);
                    tr.UseOrientation = true;
                    break;
            }
        }
    }

    /// <summary>Blend this clip's pose at <paramref name="time"/> over whatever the nodes already
    /// hold, by <paramref name="weight"/> (0 = leave alone, 1 = fully this clip). Direct and unmixed,
    /// like <see cref="Apply"/>; the <see cref="Animator"/> mixes through its own buffers.</summary>
    public void Blend(float time, float weight)
    {
        if (weight <= 0f)
            return;
        if (weight >= 1f)
        {
            Apply(time);
            return;
        }

        foreach (var ch in Channels)
        {
            if (ch.Target == null)
                continue;
            var tr = ch.Target.Transform;
            switch (ch.Path)
            {
                case AnimationPath.Translation:
                    tr.Position = Vector3.Lerp(tr.Position, ch.Sampler.SampleVec3(time), weight);
                    break;
                case AnimationPath.Scale:
                    tr.Scale = Vector3.Lerp(tr.Scale, ch.Sampler.SampleVec3(time), weight);
                    break;
                case AnimationPath.Rotation:
                    var target = ch.Sampler.SampleQuaternion(time);
                    // A node still on the Euler path has no meaningful Orientation to blend from.
                    tr.Orientation = tr.UseOrientation
                        ? Quaternion.Slerp(tr.Orientation, target, weight)
                        : target;
                    tr.UseOrientation = true;
                    break;
            }
        }
    }

    public override string ToString() => $"AnimationClip '{Name}' ({Duration:0.###}s, {Channels.Count} channels)";
}

using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Author an <see cref="AnimationClip"/> in code. Keys name joints, so one clip plays on every
/// skeleton with those joint names (a code-built creature, a glTF character).
///
/// <code>
/// var swing = new ClipBuilder("Swing", duration: 1.0f)          // rest-relative, Euler degrees
///     .Rot("upperarm_r", 0.00f, x: 0)
///     .Rot("upperarm_r", 0.40f, x: -165, z: 15)                  // windup: arm overhead
///     .Rot("upperarm_r", 0.55f, x: -35)                          // the strike
///     .Rot("upperarm_r", 1.00f, x: 0)
///     .Rot("chest",      0.40f, y: 25).Rot("chest", 0.55f, y: -30)
///     .Mark("windupEnd", 0.40f).Mark("activeEnd", 0.55f)
///     .Interp(Interpolation.Cubic)
///     .Build();
///
/// // long tracks read better per joint:
/// var b = new ClipBuilder("Walk", 1f).Interp(Interpolation.Cubic);
/// b.Track("thigh_l").Euler(0, x: -25).Euler(0.5f, x: 20).Euler(1, x: -25);
/// b.Track("hips", AnimationPath.Translation).Key(0, 0, -0.03f, 0).Key(0.25f, 0, 0.01f, 0)...;
/// </code>
///
/// <para><b>Rest-relative by default</b>: a rotation key is applied ON TOP of the joint's rest
/// rotation (in the joint's own frame), a position key is an offset from its rest position, a scale
/// key multiplies its rest scale. So <c>Rot("elbow", t, x: 40)</c> means "bend 40 degrees from the
/// bind pose" on any rig. Pass <c>restRelative: false</c> for absolute local values.</para>
///
/// <para><b>Euler order</b>: X, then Y, then Z about the parent's axes — the same as
/// <see cref="Transform.Rotation"/>. Use <see cref="RotQ"/> for anything Euler makes awkward.</para>
///
/// <para>A joint with keys at some times but not others is fine — each track only interpolates its
/// own keys. Unkeyed joints are not touched at all.</para>
/// </summary>
public sealed class ClipBuilder
{
    private readonly string _name;
    private readonly float _duration;
    private readonly bool _restRelative;
    private Interpolation _defaultInterp = Interpolation.Linear;
    private readonly List<TrackBuilder> _tracks = new();
    private readonly List<(string name, float time)> _markers = new();

    /// <param name="duration">Clip length; negative = the last key.</param>
    public ClipBuilder(string name, float duration = -1f, bool restRelative = true)
    {
        _name = name;
        _duration = duration;
        _restRelative = restRelative;
    }

    /// <summary>Interpolation for every track that doesn't set its own.</summary>
    public ClipBuilder Interp(Interpolation mode)
    {
        _defaultInterp = mode;
        return this;
    }

    /// <summary>Interpolation for one joint's tracks.</summary>
    public ClipBuilder Interp(string joint, Interpolation mode)
    {
        foreach (var t in _tracks)
        if (t.Joint == joint)
            t.Interp(mode);
        return this;
    }

    /// <summary>The track for one joint channel (created on first use).</summary>
    public TrackBuilder Track(string joint, AnimationPath path = AnimationPath.Rotation)
    {
        foreach (var t in _tracks)
        if (t.Joint == joint && t.Path == path)
            return t;
        var tb = new TrackBuilder(joint, path);
        _tracks.Add(tb);
        return tb;
    }

    /// <summary>Rotation key, Euler degrees (X, then Y, then Z).</summary>
    public ClipBuilder Rot(string joint, float time, float x = 0f, float y = 0f, float z = 0f)
    {
        Track(joint).Euler(time, x, y, z);
        return this;
    }

    /// <summary>Rotation key as a quaternion.</summary>
    public ClipBuilder RotQ(string joint, float time, Quaternion rotation)
    {
        Track(joint).Key(time, rotation);
        return this;
    }

    /// <summary>Position key (an offset from rest when rest-relative).</summary>
    public ClipBuilder Pos(string joint, float time, Vector3 position)
    {
        Track(joint, AnimationPath.Translation).Key(time, position);
        return this;
    }

    public ClipBuilder Pos(string joint, float time, float x, float y, float z) => Pos(joint, time, new Vector3(x, y, z));

    /// <summary>Scale key (a multiplier on rest scale when rest-relative).</summary>
    public ClipBuilder Scale(string joint, float time, Vector3 scale)
    {
        Track(joint, AnimationPath.Scale).Key(time, scale);
        return this;
    }

    public ClipBuilder Scale(string joint, float time, float uniform) => Scale(joint, time, new Vector3(uniform));

    /// <summary>A named time — for events and for <see cref="PhaseTiming"/> warps.</summary>
    public ClipBuilder Mark(string name, float time)
    {
        _markers.Add((name, time));
        return this;
    }

    public AnimationClip Build()
    {
        var channels = new List<AnimationChannel>(_tracks.Count);
        foreach (var t in _tracks)
        {
            var s = t.BuildSampler(_defaultInterp);
            if (s != null)
                channels.Add(new AnimationChannel(t.Joint, t.Path, s));
        }
        var clip = new AnimationClip(_name, channels, _duration, _restRelative);
        foreach (var (n, time) in _markers)
            clip.Mark(n, time);
        return clip;
    }
}

/// <summary>Keys for one joint channel. Keys may be added in any order; later keys at the same
/// time replace earlier ones.</summary>
public sealed class TrackBuilder
{
    public string Joint
    {
        get;
    }
    public AnimationPath Path
    {
        get;
    }
    private readonly SortedDictionary<float, Vector4> _keys = new();
    private Interpolation? _interp;

    internal TrackBuilder(string joint, AnimationPath path)
    {
        Joint = joint;
        Path = path;
    }

    public TrackBuilder Interp(Interpolation mode)
    {
        _interp = mode;
        return this;
    }

    /// <summary>Rotation key, Euler degrees (X, then Y, then Z).</summary>
    public TrackBuilder Euler(float time, float x = 0f, float y = 0f, float z = 0f) => Key(time, Rig.Euler(x, y, z));

    public TrackBuilder Key(float time, Quaternion q)
    {
        if (Path != AnimationPath.Rotation)
            throw new InvalidOperationException($"Track '{Joint}' is {Path}; a quaternion key needs a Rotation track.");
        q = Quaternion.Normalize(q);
        _keys[time] = new Vector4(q.X, q.Y, q.Z, q.W);
        return this;
    }

    public TrackBuilder Key(float time, Vector3 v)
    {
        if (Path == AnimationPath.Rotation)
            throw new InvalidOperationException($"Track '{Joint}' is a Rotation track; use Euler(...) or a quaternion.");
        _keys[time] = new Vector4(v, 0f);
        return this;
    }

    public TrackBuilder Key(float time, float x, float y, float z) => Key(time, new Vector3(x, y, z));

    /// <summary>Many keys at once: <c>Keys(times, t => value)</c>.</summary>
    public TrackBuilder Keys(IEnumerable<float> times, Func<float, Quaternion> value)
    {
        foreach (var t in times)
            Key(t, value(t));
        return this;
    }

    internal AnimationSampler? BuildSampler(Interpolation fallback)
    {
        if (_keys.Count == 0)
            return null;
        int comps = Path == AnimationPath.Rotation ? 4 : 3;
        var times = new float[_keys.Count];
        var values = new float[_keys.Count * comps];
        int i = 0;
        Vector4 prev = default;
        foreach (var (t, v) in _keys)
        {
            var val = v;
            // Keep consecutive quaternions in the same hemisphere so interpolation takes the short way.
            if (comps == 4 && i > 0 && Vector4.Dot(val, prev) < 0f)
                val = -val;
            times[i] = t;
            values[i * comps] = val.X;
            values[i * comps + 1] = val.Y;
            values[i * comps + 2] = val.Z;
            if (comps == 4)
                values[i * comps + 3] = val.W;
            prev = val;
            i++;
        }
        return new AnimationSampler(times, values, comps, _interp ?? fallback);
    }
}

/// <summary>
/// A sparse, name-keyed pose written by a procedural clip function — set only the joints you care
/// about. Values follow <see cref="ClipBuilder"/>'s convention: rest-relative, Euler degrees.
/// </summary>
public sealed class PoseBuilder
{
    internal readonly Dictionary<string, Quaternion> Rotations = new();
    internal readonly Dictionary<string, Vector3> Positions = new();
    internal readonly Dictionary<string, Vector3> Scales = new();

    internal void Clear()
    {
        Rotations.Clear();
        Positions.Clear();
        Scales.Clear();
    }

    public PoseBuilder Rotate(string joint, float x = 0f, float y = 0f, float z = 0f)
    {
        Rotations[joint] = Rig.Euler(x, y, z);
        return this;
    }
    public PoseBuilder Rotate(string joint, Quaternion q)
    {
        Rotations[joint] = q;
        return this;
    }
    public PoseBuilder Move(string joint, Vector3 offset)
    {
        Positions[joint] = offset;
        return this;
    }
    public PoseBuilder Move(string joint, float x, float y, float z) => Move(joint, new Vector3(x, y, z));
    public PoseBuilder Scale(string joint, Vector3 scale)
    {
        Scales[joint] = scale;
        return this;
    }
}

public sealed partial class AnimationClip
{
    /// <summary>
    /// Bake a clip from a function of time — breathing, a tail wave, a wing flap, anything easier
    /// to write as maths than as keys. Sampled at <paramref name="fps"/> into ordinary tracks, so the
    /// result blends, masks, warps and mirrors like any clip.
    /// <code>
    /// var tail = AnimationClip.Procedural("Wag", 1f, (t, p) =>
    /// {
    ///     for (int i = 0; i &lt; 5; i++) p.Rotate($"tail{i}", y: 20 * MathF.Sin(MathF.Tau * t - i * 0.6f));
    /// });
    /// </code>
    /// Values are rest-relative (Euler degrees / offsets), like <see cref="ClipBuilder"/>. Joints set
    /// at some samples and not others hold rest at the samples that omit them.
    /// </summary>
    public static AnimationClip Procedural(string name, float duration, Action<float, PoseBuilder> pose,
                                           float fps = 30f, Interpolation interpolation = Interpolation.Linear)
    {
        int n = Math.Max(2, (int)MathF.Ceiling(duration * fps) + 1);
        var times = new float[n];
        for (int i = 0; i < n; i++)
            times[i] = duration * i / (n - 1);

        var pb = new PoseBuilder();
        var rot = new Dictionary<string, Quaternion[]>();
        var pos = new Dictionary<string, Vector3[]>();
        var scl = new Dictionary<string, Vector3[]>();
        for (int i = 0; i < n; i++)
        {
            pb.Clear();
            pose(times[i], pb);
            foreach (var (j, q) in pb.Rotations)
                Track(rot, j, n, Quaternion.Identity)[i] = q;
            foreach (var (j, v) in pb.Positions)
                Track(pos, j, n, Vector3.Zero)[i] = v;
            foreach (var (j, v) in pb.Scales)
                Track(scl, j, n, Vector3.One)[i] = v;
        }

        var channels = new List<AnimationChannel>();
        foreach (var (j, qs) in rot)
            channels.Add(new AnimationChannel(j, AnimationPath.Rotation, QuatSampler(times, qs, interpolation)));
        foreach (var (j, vs) in pos)
            channels.Add(new AnimationChannel(j, AnimationPath.Translation, VecSampler(times, vs, interpolation)));
        foreach (var (j, vs) in scl)
            channels.Add(new AnimationChannel(j, AnimationPath.Scale, VecSampler(times, vs, interpolation)));
        return new AnimationClip(name, channels, duration, restRelative: true);

        static T[] Track<T>(Dictionary<string, T[]> d, string joint, int n, T fill)
        {
            if (d.TryGetValue(joint, out var a))
                return a;
            a = new T[n];
            Array.Fill(a, fill);
            d[joint] = a;
            return a;
        }
    }

    /// <summary>
    /// Bake a clip from a function returning a whole <see cref="Pose"/> of <paramref name="rig"/>
    /// (absolute local transforms). Only joints that move, or differ from rest, get tracks.
    /// <code>
    /// var p = new Pose(anim.Rig);
    /// var clip = AnimationClip.FromFunction("Bob", anim.Rig, 2f, t => p.SetToRest().Rotate("spine", x: 5 * MathF.Sin(MathF.PI * t)));
    /// </code>
    /// </summary>
    public static AnimationClip FromFunction(string name, Rig rig, float duration, Func<float, Pose> pose,
                                             float fps = 30f, Interpolation interpolation = Interpolation.Linear)
    {
        int n = Math.Max(2, (int)MathF.Ceiling(duration * fps) + 1);
        var times = new float[n];
        for (int i = 0; i < n; i++)
            times[i] = duration * i / (n - 1);
        int jc = rig.Count;
        var r = new Quaternion[jc, n];
        var p = new Vector3[jc, n];
        var s = new Vector3[jc, n];
        for (int i = 0; i < n; i++)
        {
            var pz = pose(times[i]);
            for (int j = 0; j < jc && j < pz.Count; j++)
            {
                r[j, i] = pz.Rotations[j];
                p[j, i] = pz.Positions[j];
                s[j, i] = pz.Scales[j];
            }
        }
        var channels = new List<AnimationChannel>();
        for (int j = 0; j < jc; j++)
        {
            bool rv = false, pv = false, sv = false;
            for (int i = 0; i < n; i++)
            {
                rv |= MathF.Abs(Quaternion.Dot(r[j, i], rig.RestR[j])) < 1f - 1e-6f;
                pv |= Vector3.DistanceSquared(p[j, i], rig.RestT[j]) > 1e-10f;
                sv |= Vector3.DistanceSquared(s[j, i], rig.RestS[j]) > 1e-10f;
            }
            string jn = rig.NameOf(j);
            if (rv)
            {
                var qs = new Quaternion[n];
                for (int i = 0; i < n; i++)
                    qs[i] = r[j, i];
                channels.Add(new AnimationChannel(jn, AnimationPath.Rotation, QuatSampler(times, qs, interpolation)));
            }
            if (pv)
            {
                var vs = new Vector3[n];
                for (int i = 0; i < n; i++)
                    vs[i] = p[j, i];
                channels.Add(new AnimationChannel(jn, AnimationPath.Translation, VecSampler(times, vs, interpolation)));
            }
            if (sv)
            {
                var vs = new Vector3[n];
                for (int i = 0; i < n; i++)
                    vs[i] = s[j, i];
                channels.Add(new AnimationChannel(jn, AnimationPath.Scale, VecSampler(times, vs, interpolation)));
            }
        }
        return new AnimationClip(name, channels, duration, restRelative: false);
    }

    private static AnimationSampler QuatSampler(float[] times, Quaternion[] qs, Interpolation mode)
    {
        var v = new float[qs.Length * 4];
        Quaternion prev = Quaternion.Identity;
        for (int i = 0; i < qs.Length; i++)
        {
            var q = Quaternion.Normalize(qs[i]);
            if (i > 0 && Quaternion.Dot(q, prev) < 0f)
                q = Quaternion.Negate(q);
            v[i * 4] = q.X;
            v[i * 4 + 1] = q.Y;
            v[i * 4 + 2] = q.Z;
            v[i * 4 + 3] = q.W;
            prev = q;
        }
        return new AnimationSampler(times, v, 4, mode);
    }

    private static AnimationSampler VecSampler(float[] times, Vector3[] vs, Interpolation mode)
    {
        var v = new float[vs.Length * 3];
        for (int i = 0; i < vs.Length; i++)
        {
            v[i * 3] = vs[i].X;
            v[i * 3 + 1] = vs[i].Y;
            v[i * 3 + 2] = vs[i].Z;
        }
        return new AnimationSampler(times, v, 3, mode);
    }

    // ───────────────────────────────────────────────────────────── mirroring

    /// <summary>
    /// Left/right mirror of this clip across the character's X = 0 plane, in each joint's LOCAL
    /// space: joint names swap by convention (<c>_l/_r</c>, <c>.L/.R</c>, <c>Left/Right</c>, <c>l_/r_</c>),
    /// rotations (x, y, z, w) become (x, −y, −z, w) and positions negate X.
    ///
    /// <para>Exact for rigs whose left and right joint frames are mirror images with no rest
    /// rotation — the engine's <see cref="Humanoid"/> and most code-built creatures. For a glTF
    /// skeleton with arbitrary bone axes use <see cref="Mirror(Rig, string?)"/>.</para>
    /// </summary>
    public AnimationClip Mirror(string? name = null)
    {
        var channels = new List<AnimationChannel>(Channels.Count);
        foreach (var ch in Channels)
        {
            var s = ch.Sampler;
            var v = (float[])s.Values.Clone();
            int stride = s.Components;
            for (int i = 0; i < v.Length; i += stride)
            {
                if (ch.Path == AnimationPath.Rotation)
                {
                    v[i + 1] = -v[i + 1];
                    v[i + 2] = -v[i + 2];
                }
                else if (ch.Path == AnimationPath.Translation)
                    v[i] = -v[i];
            }
            channels.Add(new AnimationChannel(MirrorName(ch.JointName), ch.Path,
                                              new AnimationSampler(s.Times, v, s.Components, s.Mode)));
        }
        var clip = new AnimationClip(name ?? Name + "_mirror", channels, Duration, RestRelative);
        foreach (var (m, t) in Markers)
            clip.Mark(m, t);
        return clip;
    }

    /// <summary>
    /// Left/right mirror in MODEL space, correct for any rig whose rest pose is symmetric (glTF
    /// characters with arbitrary bone axes). The clip is sampled at every key time on
    /// <paramref name="rig"/>, each joint's model-space transform is reflected across X = 0 and
    /// re-expressed in its mirrored parent, and the result is written as absolute tracks (cubic
    /// sources are resampled at 60 fps and stay cubic).
    /// </summary>
    public AnimationClip Mirror(Rig rig, string? name = null)
    {
        // Output interpolation follows the source; smooth sources are also sampled on a 30 fps grid
        // so the mirrored curve keeps its shape between the original keys (60 fps).
        bool allStep = Channels.Count > 0 && Channels.All(c => c.Sampler.Mode == Interpolation.Step);
        bool smooth = Channels.Any(c => c.Sampler.Mode is Interpolation.Cubic or Interpolation.CubicSpline);
        var mode = allStep ? Interpolation.Step : smooth ? Interpolation.Cubic : Interpolation.Linear;
        var timeSet = new SortedSet<float> { 0f, Duration };
        foreach (var ch in Channels)
        foreach (var t in ch.Sampler.Times)
            timeSet.Add(t);
        if (!allStep)
            for (int g = 1; g * (1f / 60f) < Duration; g++)
                timeSet.Add(g / 60f);
        var times = timeSet.Where(t => t >= 0f && t <= Duration + 1e-6f).ToArray();
        int n = times.Length, jc = rig.Count;

        // which joints the clip touches, and their mirror partners
        var bound = new int[Channels.Count];
        var animated = new bool[jc];
        for (int c = 0; c < Channels.Count; c++)
        {
            var ch = Channels[c];
            int j = ch.Target != null ? rig.IndexOf(ch.Target) : -1;
            if (j < 0)
                j = rig.IndexOf(ch.JointName);
            bound[c] = j;
            if (j >= 0)
                animated[j] = true;
        }
        var partner = new int[jc];
        for (int j = 0; j < jc; j++)
        {
            int p = rig.IndexOf(MirrorName(rig.NameOf(j)));
            partner[j] = p >= 0 ? p : j;
        }
        var outJoints = new List<int>();
        for (int j = 0; j < jc; j++)
        if (animated[partner[j]] || animated[j])
            outJoints.Add(j);

        var localT = new Vector3[jc];
        var localR = new Quaternion[jc];
        var localS = new Vector3[jc];
        var model = new Matrix4x4[jc];
        var mirrored = new Matrix4x4[jc];
        var outR = outJoints.ToDictionary(j => j, _ => new Quaternion[n]);
        var outT = outJoints.ToDictionary(j => j, _ => new Vector3[n]);
        var mirror = Matrix4x4.CreateScale(-1f, 1f, 1f);

        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < jc; j++)
            {
                localT[j] = rig.RestT[j];
                localR[j] = rig.RestR[j];
                localS[j] = rig.RestS[j];
            }
            for (int c = 0; c < Channels.Count; c++)
            {
                int j = bound[c];
                if (j < 0)
                    continue;
                var ch = Channels[c];
                switch (ch.Path)
                {
                    case AnimationPath.Rotation:
                        var q = ch.Sampler.SampleQuaternion(times[i]);
                        localR[j] = RestRelative ? rig.RestR[j] * q : q;
                        break;
                    case AnimationPath.Translation:
                        var t = ch.Sampler.SampleVec3(times[i]);
                        localT[j] = RestRelative ? rig.RestT[j] + t : t;
                        break;
                    default:
                        var s = ch.Sampler.SampleVec3(times[i]);
                        localS[j] = RestRelative ? rig.RestS[j] * s : s;
                        break;
                }
            }
            // Model space = relative to the rig root's parent (the root's own transform included,
            // and mirrored like everything else).
            for (int j = 0; j < jc; j++)
            {
                var local = Matrix4x4.CreateScale(localS[j]) * Matrix4x4.CreateFromQuaternion(localR[j]) * Matrix4x4.CreateTranslation(localT[j]);
                int p = rig.ParentOf(j);
                model[j] = p >= 0 ? local * model[p] : local;
            }
            for (int j = 0; j < jc; j++)
                mirrored[j] = mirror * model[partner[j]] * mirror;
            foreach (var j in outJoints)
            {
                int p = rig.ParentOf(j);
                var local = p >= 0 && Matrix4x4.Invert(mirrored[p], out var inv) ? mirrored[j] * inv : mirrored[j];
                Matrix4x4.Decompose(local, out _, out var r, out var tr);
                outR[j][i] = r;
                outT[j][i] = tr;
            }
        }

        var channels = new List<AnimationChannel>();
        foreach (var j in outJoints)
        {
            string jn = rig.NameOf(j);
            channels.Add(new AnimationChannel(jn, AnimationPath.Rotation, QuatSampler(times, outR[j], mode)));
            bool moves = false;
            for (int i = 0; i < n; i++)
                moves |= Vector3.DistanceSquared(outT[j][i], rig.RestT[j]) > 1e-10f;
            if (moves)
                channels.Add(new AnimationChannel(jn, AnimationPath.Translation, VecSampler(times, outT[j], mode)));
        }
        var clip = new AnimationClip(name ?? Name + "_mirror", channels, Duration, restRelative: false);
        foreach (var (m, t) in Markers)
            clip.Mark(m, t);
        return clip;
    }

    /// <summary>The left/right counterpart of a joint name, or the name itself when it has no side:
    /// <c>hand_l↔hand_r</c>, <c>Hand.L↔Hand.R</c>, <c>LeftArm↔RightArm</c>, <c>l_foot↔r_foot</c>.</summary>
    public static string MirrorName(string name)
    {
        string[] words = { "Left", "Right", "left", "right", "LEFT", "RIGHT" };
        for (int i = 0; i < words.Length; i += 2)
        {
            int a = name.IndexOf(words[i], StringComparison.Ordinal);
            if (a >= 0)
                return name[..a] + words[i + 1] + name[(a + words[i].Length)..];
            int b = name.IndexOf(words[i + 1], StringComparison.Ordinal);
            if (b >= 0)
                return name[..b] + words[i] + name[(b + words[i + 1].Length)..];
        }
        if (name.Length >= 2)
        {
            char sep = name[^2], side = name[^1];
            if (sep is '_' or '.' or '-' or ' ' && Swap(side, out char other))
                return name[..^1] + other;
            sep = name[1];
            side = name[0];
            if (sep is '_' or '.' or '-' or ' ' && Swap(side, out other))
                return other + name[1..];
        }
        return name;

        static bool Swap(char c, out char o)
        {
            o = c switch
            {
                'l' => 'r',
                'r' => 'l',
                'L' => 'R',
                'R' => 'L',
                _ => '\0'
            };
            return o != '\0';
        }
    }
}

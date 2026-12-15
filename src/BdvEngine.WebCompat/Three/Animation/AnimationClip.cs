using System.Dynamic;
using System.Text.RegularExpressions;

namespace BdvEngine.Three;

/// <summary>three.js <c>AnimationClip</c>: a reusable set of keyframe tracks (one animation).</summary>
public class AnimationClip
{
    public string name;
    public List<KeyframeTrack> tracks;
    /// <summary>Seconds; a negative value passed to the constructor is computed from the tracks.</summary>
    public double duration;
    public int blendMode;
    public string uuid = MathUtils.generateUUID();
    public dynamic userData = new ExpandoObject();

    /// <param name="tracks">Kept by reference when it is a <c>List&lt;KeyframeTrack&gt;</c> (like the JS array).</param>
    public AnimationClip(string name = "", double duration = -1, IEnumerable<KeyframeTrack>? tracks = null, int blendMode = THREE.NormalAnimationBlendMode)
    {
        this.name = name;
        this.tracks = tracks as List<KeyframeTrack> ?? tracks?.ToList() ?? new List<KeyframeTrack>();
        this.duration = duration;
        this.blendMode = blendMode;
        // this means it should figure out its duration by scanning the tracks
        if (this.duration < 0)
            resetDuration();
    }

    /// <summary>Creates a clip cycling through morph targets (each gets a 0→1→0 NumberKeyframeTrack on
    /// <c>.morphTargetInfluences[name]</c>).</summary>
    public static AnimationClip CreateFromMorphTargetSequence(string name, IList<string> morphTargetSequence, double fps, bool noLoop = false)
    {
        int numMorphTargets = morphTargetSequence.Count;
        var tracks = new List<KeyframeTrack>();

        for (int i = 0; i < numMorphTargets; i++)
        {
            var times = new List<double>
            {
                (i + numMorphTargets - 1) % numMorphTargets,
                i,
                (i + 1) % numMorphTargets,
            };
            var values = new List<double> { 0, 1, 0 };

            var order = AnimationUtils.getKeyframeOrder(times);
            times = AnimationUtils.sortedArray(times, 1, order);
            values = AnimationUtils.sortedArray(values, 1, order);

            // if there is a key at the first frame, duplicate it as the last frame as well for perfect loop.
            if (!noLoop && times[0] == 0)
            {
                times.Add(numMorphTargets);
                values.Add(values[0]);
            }

            tracks.Add(new NumberKeyframeTrack(".morphTargetInfluences[" + morphTargetSequence[i] + "]", times, values).scale(1.0 / fps));
        }

        return new AnimationClip(name, -1, tracks);
    }

    /// <summary>Overload taking morph attributes (their <c>name</c>s are used, like three).</summary>
    public static AnimationClip CreateFromMorphTargetSequence(string name, IEnumerable<BufferAttribute> morphTargetSequence, double fps, bool noLoop = false)
        => CreateFromMorphTargetSequence(name, morphTargetSequence.Select(m => m.name).ToList(), fps, noLoop);

    /// <summary>Returns the clip named <paramref name="name"/> from a list, or null.</summary>
    public static AnimationClip? findByName(IList<AnimationClip> clipArray, string name)
    {
        for (int i = 0; i < clipArray.Count; i++)
            if (clipArray[i].name == name)
                return clipArray[i];
        return null;
    }

    /// <summary>Returns the clip named <paramref name="name"/> from <c>object.animations</c>, or null.</summary>
    public static AnimationClip? findByName(Object3D o, string name) => findByName(o.animations, name);

    private static readonly Regex _morphPattern = new(@"^([\w-]*?)([\d]+)$", RegexOptions.ECMAScript | RegexOptions.CultureInvariant);

    /// <summary>Groups morph targets named like <c>"name_001"</c> / <c>"walk12"</c> into one clip per prefix.</summary>
    public static List<AnimationClip> CreateClipsFromMorphTargetSequences(IList<string> morphTargets, double fps, bool noLoop = false)
    {
        var animationToMorphTargets = new OrderedDictionary<string, List<string>>();

        // tested with https://regex101.com/ on trick sequences
        // such flamingo_flyA_003, flamingo_run1_003, crdeath0059
        for (int i = 0, il = morphTargets.Count; i < il; i++)
        {
            var morphTarget = morphTargets[i];
            var parts = _morphPattern.Match(morphTarget);
            if (parts.Success && parts.Groups.Count > 1)
            {
                string name = parts.Groups[1].Value;
                if (!animationToMorphTargets.TryGetValue(name, out var animationMorphTargets))
                    animationToMorphTargets[name] = animationMorphTargets = new List<string>();
                animationMorphTargets.Add(morphTarget);
            }
        }

        var clips = new List<AnimationClip>();
        foreach (var kv in animationToMorphTargets)
            clips.Add(CreateFromMorphTargetSequence(kv.Key, kv.Value, fps, noLoop));
        return clips;
    }

    /// <summary>Overload taking morph attributes (their <c>name</c>s are used, like three).</summary>
    public static List<AnimationClip> CreateClipsFromMorphTargetSequences(IEnumerable<BufferAttribute> morphTargets, double fps, bool noLoop = false)
        => CreateClipsFromMorphTargetSequences(morphTargets.Select(m => m.name).ToList(), fps, noLoop);

    /// <summary>Sets <see cref="duration"/> to the last keyframe time of the longest track.</summary>
    public AnimationClip resetDuration()
    {
        double d = 0;
        for (int i = 0, n = tracks.Count; i != n; ++i)
        {
            var track = tracks[i];
            d = JsMath.max(d, track.times[track.times.length - 1]);
        }
        duration = d;
        return this;
    }

    /// <summary>Trims all tracks to the clip's duration.</summary>
    public AnimationClip trim()
    {
        for (int i = 0; i < tracks.Count; i++)
            tracks[i].trim(0, duration);
        return this;
    }

    /// <summary>Validates every track; true when all are valid.</summary>
    public bool validate()
    {
        bool valid = true;
        for (int i = 0; i < tracks.Count; i++)
            valid = valid && tracks[i].validate();
        return valid;
    }

    /// <summary>Optimizes every track by removing redundant keyframes.</summary>
    public AnimationClip optimize()
    {
        for (int i = 0; i < tracks.Count; i++)
            tracks[i].optimize();
        return this;
    }

    /// <summary>A copy of the clip with cloned tracks (and a new uuid).</summary>
    public virtual AnimationClip clone()
    {
        var t = new List<KeyframeTrack>();
        for (int i = 0; i < tracks.Count; i++)
            t.Add(tracks[i].clone());
        var clip = (AnimationClip)MemberwiseClone();
        clip.tracks = t;
        clip.uuid = MathUtils.generateUUID();
        clip.userData = UserData.Clone((object?)userData);
        if (clip.duration < 0)
            clip.resetDuration();
        return clip;
    }

    public override string ToString() => $"AnimationClip('{name}')";
}

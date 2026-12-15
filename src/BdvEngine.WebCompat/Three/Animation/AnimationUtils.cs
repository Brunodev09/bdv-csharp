using System.Collections;

namespace BdvEngine.Three;

/// <summary>three.js <c>AnimationUtils</c>: array helpers and clip tools (<see cref="subclip"/>,
/// <see cref="makeClipAdditive"/>).</summary>
public static class AnimationUtils
{
    /// <summary>
    /// three's <c>convertArray(array, type)</c>: returns <paramref name="array"/> itself when it already is of
    /// <paramref name="type"/>, else a converted copy. <paramref name="type"/> is a <see cref="TypedArray"/> subclass
    /// (<c>typeof(Float32Array)</c>, <c>typeof(Float64Array)</c>, ...) or <c>typeof(JsArray)</c> for a plain JS Array
    /// (three's <c>Array</c>). <paramref name="array"/> may be a TypedArray, <see cref="JsArrayLike"/>, a .NET array
    /// or list.
    /// </summary>
    public static TypedArray? convertArray(object? array, Type type)
    {
        if (array is JsArrayLike like)
            array = like.source;
        if (array == null)
            return null;
        if (array.GetType() == type)
            return (TypedArray)array;

        if (type == typeof(JsArray))
        {
            // create Array
            if (array is object?[] oa && array.GetType() == typeof(object[]))
                return new JsArray(oa);
            var like2 = ToLike(array);
            var r = new JsArray(like2.length);
            for (int i = 0; i < r.items.Length; i++)
                r.items[i] = like2.GetObject(i);
            return r;
        }

        // create typed array
        var src = ToLike(array);
        int n = src.length;
        TypedArray dst;
        if (type == typeof(Float32Array))
            dst = new Float32Array(n);
        else if (type == typeof(Float64Array))
            dst = new Float64Array(n);
        else
            dst = (TypedArray)Activator.CreateInstance(type, n)!;
        if (dst is Float32Array f32 && array is float[] fa)
        {
            Array.Copy(fa, f32.array, n);
            return dst;
        }
        for (int i = 0; i < n; i++)
            dst[i] = src.GetNumber(i);
        return dst;
    }

    private static JsArrayLike ToLike(object array) => array switch
    {
        JsArrayLike l => l,
        TypedArray t => t,
        double[] d => d,
        float[] f => f,
        int[] n => n,
        List<double> d => d,
        List<float> f => f,
        List<int> n => n,
        bool[] b => b,
        string[] s => s,
        List<bool> b => b,
        List<string> s => s,
        object?[] o => o,
        List<object?> o => o,
        IEnumerable<double> e => JsArrayLike.From(e),
        IEnumerable e => JsArrayLike.FromObjects(e.Cast<object?>()),
        _ => throw new ArgumentException("THREE.AnimationUtils.convertArray: unsupported array " + array.GetType().Name),
    };

    /// <summary>True for numeric typed arrays (not for a <see cref="JsArray"/>).</summary>
    public static bool isTypedArray(object? obj) => obj is TypedArray t && t is not JsArray;

    /// <summary>Whether <paramref name="settings"/> holds Bézier tangents.</summary>
    public static bool hasTangents(KeyframeTrackSettings? settings) => settings != null && settings.inTangents != null && settings.outTangents != null;

    /// <summary>Legacy (three &lt; r150) <c>arraySlice</c>: <c>array.slice(from, to)</c> keeping the array type.</summary>
    public static TypedArray arraySlice(TypedArray array, int from = 0, int to = int.MaxValue) => AnimArr.Slice(array, from, System.Math.Min(to, array.length));

    /// <summary>The indices that sort <paramref name="times"/> (stable, like JS <c>Array.prototype.sort</c>).</summary>
    public static int[] getKeyframeOrder(IList<double> times)
    {
        int n = times.Count;
        var result = new int[n];
        for (int i = 0; i != n; ++i)
            result[i] = i;
        return StableSort(result, (i, j) => times[i] - times[j]);
    }

    public static int[] getKeyframeOrder(TypedArray times)
    {
        int n = times.length;
        var result = new int[n];
        for (int i = 0; i != n; ++i)
            result[i] = i;
        return StableSort(result, (i, j) => times[i] - times[j]);
    }

    private static int[] StableSort(int[] a, Func<int, int, double> compare)
    {
        // JS sort semantics: comparator result < 0 → a first, > 0 → b first, otherwise (0 / NaN) keep order.
        return a.OrderBy(x => x, Comparer<int>.Create((x, y) =>
        {
            double d = compare(x, y);
            return d < 0 ? -1 : d > 0 ? 1 : 0;
        })).ToArray();
    }

    /// <summary>Sorts <paramref name="values"/> (blocks of <paramref name="stride"/>) by <paramref name="order"/>,
    /// into a new array of the same type.</summary>
    public static TypedArray sortedArray(TypedArray values, int stride, IList<int> order)
    {
        int nValues = values.length;
        var result = values.CloneEmpty(nValues);
        for (int i = 0, dstOffset = 0; dstOffset != nValues; ++i)
        {
            int srcOffset = order[i] * stride;
            for (int j = 0; j != stride; ++j)
                AnimArr.Copy(result, dstOffset++, values, srcOffset + j);
        }
        return result;
    }

    public static double[] sortedArray(double[] values, int stride, IList<int> order) => SortedList(values, stride, order).ToArray();
    public static List<double> sortedArray(List<double> values, int stride, IList<int> order) => SortedList(values, stride, order);
    public static object?[] sortedArray(object?[] values, int stride, IList<int> order) => SortedList(values, stride, order).ToArray();

    private static List<T> SortedList<T>(IList<T> values, int stride, IList<int> order)
    {
        int nValues = values.Count;
        var result = new List<T>(nValues);
        for (int i = 0; result.Count != nValues; ++i)
        {
            int srcOffset = order[i] * stride;
            for (int j = 0; j != stride; ++j)
                result.Add(values[srcOffset + j]);
        }
        return result;
    }

    /// <summary>
    /// three's <c>flattenJSON(jsonKeys, times, values, valuePropertyName)</c>: collects <c>key.time</c> and
    /// <c>key[valuePropertyName]</c> of keyframe dictionaries (e.g. parsed JSON or ExpandoObjects). A value may be a
    /// number, a bool / string, an array of numbers, or an object with <c>toArray</c> (Vector3, Quaternion, Color...).
    /// </summary>
    public static void flattenJSON(IList<IDictionary<string, object?>> jsonKeys, List<double> times, List<object?> values, string valuePropertyName)
    {
        int i = 1;
        var key = jsonKeys.Count > 0 ? jsonKeys[0] : null;
        while (key != null && Prop(key, valuePropertyName) == null)
            key = i < jsonKeys.Count ? jsonKeys[i++] : null;
        if (key == null)
            return; // no data
        var value = Prop(key, valuePropertyName);
        if (value == null)
            return; // no data

        do
        {
            value = Prop(key, valuePropertyName);
            if (value != null)
            {
                times.Add(JsArray.JsNumber(Prop(key, "time")));
                switch (value)
                {
                    case string or bool:
                        values.Add(value);
                        break;
                    case IEnumerable e:
                        foreach (var x in e)
                            values.Add(x is string or bool ? x : JsArray.JsNumber(x));
                        break;
                    case Vector2 v2:
                        values.Add(v2.x);
                        values.Add(v2.y);
                        break;
                    case Vector3 v3:
                        values.Add(v3.x);
                        values.Add(v3.y);
                        values.Add(v3.z);
                        break;
                    case Vector4 v4:
                        values.Add(v4.x);
                        values.Add(v4.y);
                        values.Add(v4.z);
                        values.Add(v4.w);
                        break;
                    case Quaternion q:
                        values.Add(q.x);
                        values.Add(q.y);
                        values.Add(q.z);
                        values.Add(q.w);
                        break;
                    case Color c:
                        values.Add(c.r);
                        values.Add(c.g);
                        values.Add(c.b);
                        break;
                    default:
                        values.Add(JsArray.JsNumber(value));
                        break;
                }
            }
            key = i < jsonKeys.Count ? jsonKeys[i++] : null;
        } while (key != null);
    }

    /// <summary>Numeric overload of <see cref="flattenJSON(IList{IDictionary{string, object?}}, List{double}, List{object?}, string)"/>.</summary>
    public static void flattenJSON(IList<IDictionary<string, object?>> jsonKeys, List<double> times, List<double> values, string valuePropertyName)
    {
        var tmp = new List<object?>();
        flattenJSON(jsonKeys, times, tmp, valuePropertyName);
        foreach (var v in tmp)
            values.Add(JsArray.JsNumber(v));
    }

    private static object? Prop(IDictionary<string, object?> d, string name) => d.TryGetValue(name, out var v) ? v : null;

    /// <summary>A new clip with the keyframes of <paramref name="sourceClip"/> in frames
    /// [<paramref name="startFrame"/>, <paramref name="endFrame"/>) at <paramref name="fps"/>, shifted to start at 0.</summary>
    public static AnimationClip subclip(AnimationClip sourceClip, string name, double startFrame, double endFrame, double fps = 30)
    {
        var clip = sourceClip.clone();
        clip.name = name;
        var tracks = new List<KeyframeTrack>();

        for (int i = 0; i < clip.tracks.Count; ++i)
        {
            var track = clip.tracks[i];
            int valueSize = track.getValueSize();
            var times = new List<double>();
            var values = new List<object?>();

            for (int j = 0; j < track.times.length; ++j)
            {
                double frame = track.times[j] * fps;
                if (frame < startFrame || frame >= endFrame)
                    continue;
                times.Add(track.times[j]);
                for (int k = 0; k < valueSize; ++k)
                    values.Add(AnimArr.Get(track.values, j * valueSize + k));
            }

            if (times.Count == 0)
                continue;

            track.times = (Float32Array)convertArray(times, track.times.GetType())!;
            track.values = convertArray(values, track.values.GetType())!;
            tracks.Add(track);
        }

        clip.tracks = tracks;

        // find minimum .times value across all tracks in the trimmed clip
        double minStartTime = double.PositiveInfinity;
        for (int i = 0; i < clip.tracks.Count; ++i)
            if (minStartTime > clip.tracks[i].times[0])
                minStartTime = clip.tracks[i].times[0];

        // shift all tracks such that clip begins at t=0
        for (int i = 0; i < clip.tracks.Count; ++i)
            clip.tracks[i].shift(-1 * minStartTime);

        clip.resetDuration();
        return clip;
    }

    /// <summary>Converts the keyframes of <paramref name="targetClip"/> to deltas from the pose of
    /// <paramref name="referenceClip"/> at <paramref name="referenceFrame"/>, and makes it additive.</summary>
    public static AnimationClip makeClipAdditive(AnimationClip targetClip, double referenceFrame = 0, AnimationClip? referenceClip = null, double fps = 30)
    {
        referenceClip ??= targetClip;
        if (fps <= 0)
            fps = 30;
        int numTracks = referenceClip.tracks.Count;
        double referenceTime = referenceFrame / fps;

        // Make each track's values relative to the values at the reference frame
        for (int i = 0; i < numTracks; ++i)
        {
            var referenceTrack = referenceClip.tracks[i];
            string referenceTrackType = referenceTrack.ValueTypeName;

            // Skip this track if it's non-numeric
            if (referenceTrackType == "bool" || referenceTrackType == "string")
                continue;

            // Find the track in the target clip whose name and type matches the reference track
            var targetTrack = targetClip.tracks.Find(track => track.name == referenceTrack.name && track.ValueTypeName == referenceTrackType);
            if (targetTrack == null)
                continue;

            int referenceOffset = 0;
            int referenceValueSize = referenceTrack.getValueSize();
            if (referenceTrack.isInterpolantFactoryMethodGLTFCubicSpline)
                referenceOffset = referenceValueSize / 3;

            int targetOffset = 0;
            int targetValueSize = targetTrack.getValueSize();
            if (targetTrack.isInterpolantFactoryMethodGLTFCubicSpline)
                targetOffset = targetValueSize / 3;

            int lastIndex = referenceTrack.times.length - 1;
            TypedArray referenceValue;

            // Find the value to subtract out of the track
            if (referenceTime <= referenceTrack.times[0])
            {
                // Reference frame is earlier than the first keyframe, so just use the first keyframe
                int startIndex = referenceOffset, endIndex = referenceValueSize - referenceOffset;
                referenceValue = AnimArr.Slice(referenceTrack.values, startIndex, endIndex);
            }
            else if (referenceTime >= referenceTrack.times[lastIndex])
            {
                // Reference frame is after the last keyframe, so just use the last keyframe
                int startIndex = lastIndex * referenceValueSize + referenceOffset;
                int endIndex = startIndex + referenceValueSize - referenceOffset;
                referenceValue = AnimArr.Slice(referenceTrack.values, startIndex, endIndex);
            }
            else
            {
                // Interpolate to the reference value
                var interpolant = referenceTrack.createInterpolant();
                int startIndex = referenceOffset, endIndex = referenceValueSize - referenceOffset;
                interpolant.evaluate(referenceTime);
                referenceValue = AnimArr.Slice(interpolant.resultBuffer, startIndex, endIndex);
            }

            // Conjugate the quaternion
            if (referenceTrackType == "quaternion")
            {
                var referenceQuat = new Quaternion().fromArray(referenceValue).normalize().conjugate();
                referenceQuat.toArray(referenceValue);
            }

            // Subtract the reference value from all of the track values
            int numTimes = targetTrack.times.length;
            for (int j = 0; j < numTimes; ++j)
            {
                int valueStart = j * targetValueSize + targetOffset;
                if (referenceTrackType == "quaternion")
                {
                    // Multiply the conjugate for quaternion track types
                    AnimArr.MultiplyQuaternionsFlat(targetTrack.values, valueStart, referenceValue, 0, targetTrack.values, valueStart);
                }
                else
                {
                    int valueEnd = targetValueSize - targetOffset * 2;
                    // Subtract each value for all other numeric track types
                    for (int k = 0; k < valueEnd; ++k)
                        targetTrack.values[valueStart + k] -= referenceValue[k];
                }
            }
        }

        targetClip.blendMode = THREE.AdditiveAnimationBlendMode;
        return targetClip;
    }
}

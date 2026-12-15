namespace BdvEngine.Three;

/// <summary>three's <c>track.createInterpolant</c> function value. It receives the track (JS <c>this</c>), so a
/// factory copied to a clone (as <see cref="KeyframeTrack.clone"/> does) samples the clone's keys, like in JS.</summary>
public delegate Interpolant InterpolantFactory(KeyframeTrack track, TypedArray? result);

/// <summary>Bézier tangents of a track (three r186 <c>track.settings = { inTangents, outTangents }</c>).</summary>
public class KeyframeTrackSettings
{
    public TypedArray? inTangents, outTangents;
}

/// <summary>
/// three.js <c>KeyframeTrack</c>: a timed sequence of keyframes for one animated property. <see cref="times"/> and
/// <see cref="values"/> are <see cref="Float32Array"/>s (a <see cref="JsArray"/> of values for the bool / string
/// tracks). Constructors take JS-like arrays (<c>double[]</c>, <c>float[]</c>, <c>List&lt;double&gt;</c>,
/// <c>Float32Array</c>, any <c>IEnumerable&lt;double&gt;</c>; <c>bool[]</c> / <c>string[]</c> / <c>object[]</c> values).
/// </summary>
public class KeyframeTrack
{
    public string name;
    public Float32Array times;
    public TypedArray values;
    /// <summary>Bézier tangents (three r186), or null.</summary>
    public KeyframeTrackSettings? settings;
    /// <summary>The <c>createInterpolant</c> function (three assigns it per instance in <see cref="setInterpolation"/>;
    /// loaders may replace it, e.g. GLTFLoader's cubic-spline factory).</summary>
    public InterpolantFactory? interpolantFactory;
    /// <summary>three's <c>createInterpolant.isInterpolantFactoryMethodGLTFCubicSpline</c> marker (set with a custom
    /// <see cref="interpolantFactory"/> whose values hold [inTangent, value, outTangent] triplets).</summary>
    public bool isInterpolantFactoryMethodGLTFCubicSpline;

    public virtual string ValueTypeName => "";
    public virtual Type TimeBufferType => typeof(Float32Array);
    public virtual Type ValueBufferType => typeof(Float32Array);
    public virtual int DefaultInterpolation => THREE.InterpolateLinear;

    public static readonly InterpolantFactory DiscreteFactory = (t, r) => t.InterpolantFactoryMethodDiscrete(r);
    public static readonly InterpolantFactory LinearFactory = (t, r) => t.InterpolantFactoryMethodLinear(r);
    public static readonly InterpolantFactory SmoothFactory = (t, r) => t.InterpolantFactoryMethodSmooth(r);
    public static readonly InterpolantFactory BezierFactory = (t, r) => t.InterpolantFactoryMethodBezier(r);

    /// <param name="interpolation">One of three's Interpolate* constants; null / 0 = <see cref="DefaultInterpolation"/>.</param>
    public KeyframeTrack(string name, JsArrayLike times, JsArrayLike values, int? interpolation = null)
    {
        if (name == null)
            throw new Exception("THREE.KeyframeTrack: track name is undefined");
        if (times == null || times.length == 0)
            throw new Exception("THREE.KeyframeTrack: no keyframes in track named " + name);
        this.name = name;
        this.times = (Float32Array)AnimationUtils.convertArray(times.source, TimeBufferType)!;
        this.values = AnimationUtils.convertArray(values?.source, ValueBufferType) ?? ValueBufferType_Empty();
        setInterpolation(interpolation is int i && i != 0 ? i : DefaultInterpolation);
    }

    public KeyframeTrack(string name, IEnumerable<double> times, IEnumerable<double> values, int? interpolation = null)
        : this(name, JsArrayLike.From(times), JsArrayLike.From(values), interpolation) { }

    private TypedArray ValueBufferType_Empty() => ValueBufferType == typeof(JsArray) ? new JsArray(0) : new Float32Array(0);

    /// <summary>JS <c>track.createInterpolant(result)</c>.</summary>
    public Interpolant createInterpolant(TypedArray? result = null)
    {
        if (interpolantFactory == null)
            throw new Exception("THREE.KeyframeTrack: no interpolant factory for track named " + name);
        return interpolantFactory(this, result);
    }

    public virtual Interpolant InterpolantFactoryMethodDiscrete(TypedArray? result) => new DiscreteInterpolant(times, values, getValueSize(), result);
    public virtual Interpolant InterpolantFactoryMethodLinear(TypedArray? result) => new LinearInterpolant(times, values, getValueSize(), result);
    public virtual Interpolant InterpolantFactoryMethodSmooth(TypedArray? result) => new CubicInterpolant(times, values, getValueSize(), result);
    public virtual Interpolant InterpolantFactoryMethodBezier(TypedArray? result)
    {
        var interpolant = new BezierInterpolant(times, values, getValueSize(), result);
        if (settings != null)
        {
            interpolant.inTangents = settings.inTangents;
            interpolant.outTangents = settings.outTangents;
        }
        return interpolant;
    }

    /// <summary>Whether this track type defines the factory method of <paramref name="interpolation"/> (three sets
    /// <c>InterpolantFactoryMethodLinear/Smooth = undefined</c> on the bool / string / quaternion prototypes).</summary>
    protected virtual bool hasInterpolantFactoryMethod(int interpolation) => true;

    public KeyframeTrack setInterpolation(int interpolation)
    {
        InterpolantFactory? factoryMethod = null;
        switch (interpolation)
        {
            case THREE.InterpolateDiscrete:
                factoryMethod = DiscreteFactory;
                break;
            case THREE.InterpolateLinear:
                factoryMethod = LinearFactory;
                break;
            case THREE.InterpolateSmooth:
                factoryMethod = SmoothFactory;
                break;
            case THREE.InterpolateBezier:
                factoryMethod = BezierFactory;
                break;
        }
        if (factoryMethod != null && !hasInterpolantFactoryMethod(interpolation))
            factoryMethod = null;

        if (factoryMethod == null)
        {
            string message = "unsupported interpolation for " + ValueTypeName + " keyframe track named " + name;
            if (interpolantFactory == null)
            {
                // fall back to default, unless the default itself is messed up
                if (interpolation != DefaultInterpolation)
                    setInterpolation(DefaultInterpolation);
                else
                    throw new Exception(message); // fatal, in this case
            }
            AnimArr.Warn("KeyframeTrack: " + message);
            return this;
        }

        interpolantFactory = factoryMethod;
        isInterpolantFactoryMethodGLTFCubicSpline = false;
        return this;
    }

    /// <summary>The Interpolate* constant of the current factory, or null for a custom one (JS <c>undefined</c>).</summary>
    public int? getInterpolation()
    {
        var f = interpolantFactory;
        if (ReferenceEquals(f, DiscreteFactory))
            return THREE.InterpolateDiscrete;
        if (ReferenceEquals(f, LinearFactory))
            return THREE.InterpolateLinear;
        if (ReferenceEquals(f, SmoothFactory))
            return THREE.InterpolateSmooth;
        if (ReferenceEquals(f, BezierFactory))
            return THREE.InterpolateBezier;
        return null;
    }

    public int getValueSize() => values.length / times.length;

    /// <summary>Moves all keyframes either forward or backward in time.</summary>
    public KeyframeTrack shift(double timeOffset)
    {
        if (timeOffset != 0.0)
        {
            var t = times;
            for (int i = 0, n = t.length; i != n; ++i)
                t[i] += timeOffset;
        }
        return this;
    }

    /// <summary>Scales all keyframe times by a factor (useful for frame ↔ seconds conversions).</summary>
    public KeyframeTrack scale(double timeScale)
    {
        if (timeScale != 1.0)
        {
            var t = times;
            for (int i = 0, n = t.length; i != n; ++i)
                t[i] *= timeScale;
            if (AnimationUtils.hasTangents(settings))
            {
                ScaleTangentTimes(settings!.inTangents!, timeScale);
                ScaleTangentTimes(settings!.outTangents!, timeScale);
            }
        }
        return this;
    }

    private static void ScaleTangentTimes(TypedArray tangents, double timeScale)
    {
        for (int i = 0, n = tangents.length; i < n; i += 2)
            tangents[i] *= timeScale;
    }

    /// <summary>Removes keyframes before <paramref name="startTime"/> and after <paramref name="endTime"/>; the track
    /// keeps at least one keyframe.</summary>
    public KeyframeTrack trim(double startTime, double endTime)
    {
        var t = times;
        int nKeys = t.length, from = 0, to = nKeys - 1;
        while (from != nKeys && t[from] < startTime)
            ++from;
        while (to != -1 && t[to] > endTime)
            --to;
        ++to; // inclusive -> exclusive bound
        if (from != 0 || to != nKeys)
        {
            // empty tracks are forbidden, so keep at least one keyframe
            if (from >= to)
            {
                to = System.Math.Max(to, 1);
                from = to - 1;
            }
            int stride = getValueSize();
            times = t.slice(from, to);
            values = AnimArr.Slice(values, from * stride, to * stride);
        }
        return this;
    }

    /// <summary>Performs minimal validation on the track; returns true if valid.</summary>
    public bool validate()
    {
        bool valid = true;
        if (times.length > 0 && values.length % times.length != 0)
        {
            AnimArr.Error("KeyframeTrack: Invalid value size in track. (" + name + ")");
            valid = false;
        }
        var t = times;
        var v = values;
        int nKeys = t.length;
        if (nKeys == 0)
        {
            AnimArr.Error("KeyframeTrack: Track is empty. (" + name + ")");
            valid = false;
        }
        double? prevTime = null;
        for (int i = 0; i != nKeys; i++)
        {
            double currTime = t[i];
            if (double.IsNaN(currTime))
            {
                AnimArr.Error("KeyframeTrack: Time is not a valid number. (" + name + ", " + i + ", " + currTime + ")");
                valid = false;
                break;
            }
            if (prevTime != null && prevTime > currTime)
            {
                AnimArr.Error("KeyframeTrack: Out of order keys. (" + name + ", " + i + ", " + currTime + ", " + prevTime + ")");
                valid = false;
                break;
            }
            prevTime = currTime;
        }
        if (v != null && AnimationUtils.isTypedArray(v))
        {
            for (int i = 0, n = v.length; i != n; ++i)
            {
                double value = v[i];
                if (double.IsNaN(value))
                {
                    AnimArr.Error("KeyframeTrack: Value is not a valid number. (" + name + ", " + i + ", " + value + ")");
                    valid = false;
                    break;
                }
            }
        }
        return valid;
    }

    /// <summary>Removes equivalent sequential keys, which are common in morph target sequences.
    /// (0,0,0,0,1,1,1,0,0,0,0,0,0,0) --> (0,0,1,1,0,0)</summary>
    public KeyframeTrack optimize()
    {
        // times or values may be shared with other tracks, so overwriting is unsafe
        var t = times.slice();
        var v = AnimArr.Slice(values);
        int stride = getValueSize();
        bool smoothInterpolation = getInterpolation() == THREE.InterpolateSmooth;
        int lastIndex = t.length - 1;
        int writeIndex = 1;

        for (int i = 1; i < lastIndex; ++i)
        {
            bool keep = false;
            double time = t[i], timeNext = t[i + 1];
            // remove adjacent keyframes scheduled at the same time
            if (time != timeNext && (i != 1 || time != t[0]))
            {
                if (!smoothInterpolation)
                {
                    // remove unnecessary keyframes same as their neighbors
                    int offset = i * stride, offsetP = offset - stride, offsetN = offset + stride;
                    for (int j = 0; j != stride; ++j)
                    {
                        if (AnimArr.NotEqual(v, offset + j, v, offsetP + j) || AnimArr.NotEqual(v, offset + j, v, offsetN + j))
                        {
                            keep = true;
                            break;
                        }
                    }
                }
                else
                    keep = true;
            }

            // in-place compaction
            if (keep)
            {
                if (i != writeIndex)
                {
                    t[writeIndex] = t[i];
                    int readOffset = i * stride, writeOffset = writeIndex * stride;
                    for (int j = 0; j != stride; ++j)
                        AnimArr.Copy(v, writeOffset + j, v, readOffset + j);
                }
                ++writeIndex;
            }
        }

        // flush last keyframe (compaction looks ahead)
        if (lastIndex > 0)
        {
            t[writeIndex] = t[lastIndex];
            for (int readOffset = lastIndex * stride, writeOffset = writeIndex * stride, j = 0; j != stride; ++j)
                AnimArr.Copy(v, writeOffset + j, v, readOffset + j);
            ++writeIndex;
        }

        if (writeIndex != t.length)
        {
            times = t.slice(0, writeIndex);
            values = AnimArr.Slice(v, 0, writeIndex * stride);
        }
        else
        {
            times = t;
            values = v;
        }
        return this;
    }

    /// <summary>A new track of the same type with copied keyframes (and the same interpolant factory).</summary>
    public virtual KeyframeTrack clone()
    {
        var track = (KeyframeTrack)MemberwiseClone();
        track.times = times.slice();
        track.values = AnimArr.Slice(values);
        track.settings = null;
        if (AnimationUtils.hasTangents(settings))
        {
            track.settings = new KeyframeTrackSettings
            {
                inTangents = AnimArr.Slice(settings!.inTangents!),
                outTangents = AnimArr.Slice(settings!.outTangents!),
            };
        }
        return track;
    }

    public override string ToString() => $"{GetType().Name}('{name}')";
}

/// <summary>three.js <c>NumberKeyframeTrack</c> (scalar numeric properties).</summary>
public class NumberKeyframeTrack : KeyframeTrack
{
    public NumberKeyframeTrack(string name, JsArrayLike times, JsArrayLike values, int? interpolation = null) : base(name, times, values, interpolation) { }
    public NumberKeyframeTrack(string name, IEnumerable<double> times, IEnumerable<double> values, int? interpolation = null) : base(name, times, values, interpolation) { }
    public override string ValueTypeName => "number";
}

/// <summary>three.js <c>VectorKeyframeTrack</c> (vector-like properties).</summary>
public class VectorKeyframeTrack : KeyframeTrack
{
    public VectorKeyframeTrack(string name, JsArrayLike times, JsArrayLike values, int? interpolation = null) : base(name, times, values, interpolation) { }
    public VectorKeyframeTrack(string name, IEnumerable<double> times, IEnumerable<double> values, int? interpolation = null) : base(name, times, values, interpolation) { }
    public override string ValueTypeName => "vector";
}

/// <summary>three.js <c>ColorKeyframeTrack</c> (color properties).</summary>
public class ColorKeyframeTrack : KeyframeTrack
{
    public ColorKeyframeTrack(string name, JsArrayLike times, JsArrayLike values, int? interpolation = null) : base(name, times, values, interpolation) { }
    public ColorKeyframeTrack(string name, IEnumerable<double> times, IEnumerable<double> values, int? interpolation = null) : base(name, times, values, interpolation) { }
    public override string ValueTypeName => "color";
}

/// <summary>three.js <c>QuaternionKeyframeTrack</c>: linear interpolation is a slerp; smooth is unsupported.</summary>
public class QuaternionKeyframeTrack : KeyframeTrack
{
    public QuaternionKeyframeTrack(string name, JsArrayLike times, JsArrayLike values, int? interpolation = null) : base(name, times, values, interpolation) { }
    public QuaternionKeyframeTrack(string name, IEnumerable<double> times, IEnumerable<double> values, int? interpolation = null) : base(name, times, values, interpolation) { }
    public override string ValueTypeName => "quaternion";
    public override Interpolant InterpolantFactoryMethodLinear(TypedArray? result) => new QuaternionLinearInterpolant(times, values, getValueSize(), result);
    protected override bool hasInterpolantFactoryMethod(int interpolation) => interpolation != THREE.InterpolateSmooth;
}

/// <summary>three.js <c>BooleanKeyframeTrack</c>: values are a <see cref="JsArray"/> of bools, discrete only.</summary>
public class BooleanKeyframeTrack : KeyframeTrack
{
    public BooleanKeyframeTrack(string name, JsArrayLike times, JsArrayLike values) : base(name, times, values) { }
    public override string ValueTypeName => "bool";
    public override Type ValueBufferType => typeof(JsArray);
    public override int DefaultInterpolation => THREE.InterpolateDiscrete;
    protected override bool hasInterpolantFactoryMethod(int interpolation) => interpolation != THREE.InterpolateLinear && interpolation != THREE.InterpolateSmooth;
}

/// <summary>three.js <c>StringKeyframeTrack</c>: values are a <see cref="JsArray"/> of strings, discrete only.</summary>
public class StringKeyframeTrack : KeyframeTrack
{
    public StringKeyframeTrack(string name, JsArrayLike times, JsArrayLike values) : base(name, times, values) { }
    public override string ValueTypeName => "string";
    public override Type ValueBufferType => typeof(JsArray);
    public override int DefaultInterpolation => THREE.InterpolateDiscrete;
    protected override bool hasInterpolantFactoryMethod(int interpolation) => interpolation != THREE.InterpolateLinear && interpolation != THREE.InterpolateSmooth;
}

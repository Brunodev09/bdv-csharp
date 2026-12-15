namespace BdvEngine.Three;

/// <summary>The ending settings of an <see cref="Interpolant"/> (three's <c>{ endingStart, endingEnd }</c>; used by
/// <see cref="CubicInterpolant"/>). AnimationAction shares one instance between all of its interpolants.</summary>
public class InterpolantSettings
{
    public int endingStart = THREE.ZeroCurvatureEnding;
    public int endingEnd = THREE.ZeroCurvatureEnding;
}

/// <summary>
/// three.js <c>Interpolant</c>: abstract base of the keyframe samplers. <see cref="evaluate"/> seeks the interval
/// around <c>t</c> (with three's cached-index linear scan + binary search) and writes the sample into
/// <see cref="resultBuffer"/>.
/// </summary>
public abstract class Interpolant
{
    public TypedArray parameterPositions;
    public int _cachedIndex;
    public TypedArray resultBuffer;
    public TypedArray sampleValues;
    public int valueSize;
    public InterpolantSettings? settings;
    public InterpolantSettings DefaultSettings_ = new();
    /// <summary>Slot in the mixer's control-interpolant pool (three's ad-hoc <c>__cacheIndex</c>).</summary>
    internal int __cacheIndex;

    /// <param name="resultBuffer">Destination of <see cref="evaluate"/>; null allocates one of
    /// <paramref name="sampleValues"/>' type (three does that for <c>undefined</c>; <c>createInterpolant(null)</c>
    /// leaves it null there, which only matters until the mixer binds its own buffer).</param>
    protected Interpolant(TypedArray parameterPositions, TypedArray sampleValues, int sampleSize, TypedArray? resultBuffer = null)
    {
        this.parameterPositions = parameterPositions;
        _cachedIndex = 0;
        this.resultBuffer = resultBuffer ?? sampleValues.CloneEmpty(sampleSize);
        this.sampleValues = sampleValues;
        valueSize = sampleSize;
    }

    private static double? At(TypedArray pp, int i) => i >= 0 && i < pp.length ? pp[i] : null;

    public TypedArray evaluate(double t)
    {
        var pp = parameterPositions;
        int i1 = _cachedIndex, right = 0;
        double? t1 = At(pp, i1), t0 = At(pp, i1 - 1);

        // validate_interval: { seek: { linear_scan: { forward_scan: ...
        if (!(t < t1))
        {
            for (int giveUpAt = i1 + 2; ;)
            {
                if (t1 == null)
                {
                    if (t < t0)
                        goto after_forward_scan;
                    // after the end of the track, make sure to keep the cached index
                    i1 = pp.length;
                    _cachedIndex = i1;
                    return copySampleValue_(i1 - 1);
                }
                if (i1 == giveUpAt)
                    break; // this loop
                t0 = t1;
                t1 = At(pp, ++i1);
                if (t < t1)
                    goto seek_done; // we have arrived at the sought interval
            }
            // prepare binary search on the right side of the index
            right = pp.length;
            goto linear_scan_done;
        }
    after_forward_scan:
        if (!(t >= t0))
        {
            // looping?
            double? t1global = At(pp, 1);
            if (t < t1global)
            {
                i1 = 2;
                t0 = t1global;
            } // + 1, using the scan for the details
            // linear reverse scan
            for (int giveUpAt = i1 - 2; ;)
            {
                if (t0 == null)
                {
                    // before start
                    _cachedIndex = 0;
                    return copySampleValue_(0);
                }
                if (i1 == giveUpAt)
                    break; // this loop
                t1 = t0;
                t0 = At(pp, --i1 - 1);
                if (t >= t0)
                    goto seek_done; // we have arrived at the sought interval
            }
            // prepare binary search on the left side of the index
            right = i1;
            i1 = 0;
            goto linear_scan_done;
        }
        // the interval is valid
        goto validate_done;

    linear_scan_done:
        // binary search
        while (i1 < right)
        {
            int mid = (int)((uint)(i1 + right) >> 1);
            if (t < pp[mid])
                right = mid;
            else
                i1 = mid + 1;
        }
        t1 = At(pp, i1);
        t0 = At(pp, i1 - 1);
        // check boundary cases, again
        if (t0 == null)
        {
            _cachedIndex = 0;
            return copySampleValue_(0);
        }
        if (t1 == null)
        {
            i1 = pp.length;
            _cachedIndex = i1;
            return copySampleValue_(i1 - 1);
        }

    seek_done:
        _cachedIndex = i1;
        intervalChanged_(i1, t0!.Value, t1!.Value);

    validate_done:
        return interpolate_(i1, t0!.Value, t, t1!.Value);
    }

    public InterpolantSettings getSettings_() => settings ?? DefaultSettings_;

    protected virtual TypedArray copySampleValue_(int index)
    {
        // copies a sample value to the result buffer
        var result = resultBuffer;
        var values = sampleValues;
        int stride = valueSize, offset = index * stride;
        for (int i = 0; i != stride; ++i)
            AnimArr.Copy(result, i, values, offset + i);
        return result;
    }

    protected abstract TypedArray interpolate_(int i1, double t0, double t, double t1);

    protected virtual void intervalChanged_(int i1, double t0, double t1)
    {
    }
}

/// <summary>three.js <c>LinearInterpolant</c>.</summary>
public class LinearInterpolant : Interpolant
{
    public LinearInterpolant(TypedArray parameterPositions, TypedArray sampleValues, int sampleSize, TypedArray? resultBuffer = null)
        : base(parameterPositions, sampleValues, sampleSize, resultBuffer) { }

    protected override TypedArray interpolate_(int i1, double t0, double t, double t1)
    {
        var result = resultBuffer;
        var values = sampleValues;
        int stride = valueSize, offset1 = i1 * stride, offset0 = offset1 - stride;
        double weight1 = (t - t0) / (t1 - t0), weight0 = 1 - weight1;
        for (int i = 0; i != stride; ++i)
            result[i] = values[offset0 + i] * weight0 + values[offset1 + i] * weight1;
        return result;
    }
}

/// <summary>three.js <c>DiscreteInterpolant</c> (step function).</summary>
public class DiscreteInterpolant : Interpolant
{
    public DiscreteInterpolant(TypedArray parameterPositions, TypedArray sampleValues, int sampleSize, TypedArray? resultBuffer = null)
        : base(parameterPositions, sampleValues, sampleSize, resultBuffer) { }

    protected override TypedArray interpolate_(int i1, double t0, double t, double t1) => copySampleValue_(i1 - 1);
}

/// <summary>three.js <c>CubicInterpolant</c>: Hermite spline with the endings in <see cref="InterpolantSettings"/>.</summary>
public class CubicInterpolant : Interpolant
{
    private double _weightPrev = -0.0, _weightNext = -0.0;
    private int _offsetPrev, _offsetNext;

    public CubicInterpolant(TypedArray parameterPositions, TypedArray sampleValues, int sampleSize, TypedArray? resultBuffer = null)
        : base(parameterPositions, sampleValues, sampleSize, resultBuffer)
    {
        DefaultSettings_ = new InterpolantSettings { endingStart = THREE.ZeroCurvatureEnding, endingEnd = THREE.ZeroCurvatureEnding };
    }

    protected override void intervalChanged_(int i1, double t0, double t1)
    {
        var pp = parameterPositions;
        int iPrev = i1 - 2, iNext = i1 + 1;
        double? tPrevN = iPrev >= 0 && iPrev < pp.length ? pp[iPrev] : null;
        double? tNextN = iNext >= 0 && iNext < pp.length ? pp[iNext] : null;
        double tPrev, tNext;

        if (tPrevN == null)
        {
            switch (getSettings_().endingStart)
            {
                case THREE.ZeroSlopeEnding:
                    // f'(t0) = 0
                    iPrev = i1;
                    tPrev = 2 * t0 - t1;
                    break;
                case THREE.WrapAroundEnding:
                    // use the other end of the curve
                    iPrev = pp.length - 2;
                    tPrev = t0 + pp[iPrev] - pp[iPrev + 1];
                    break;
                default: // ZeroCurvatureEnding
                    // f''(t0) = 0 a.k.a. Natural Spline
                    iPrev = i1;
                    tPrev = t1;
                    break;
            }
        }
        else
            tPrev = tPrevN.Value;

        if (tNextN == null)
        {
            switch (getSettings_().endingEnd)
            {
                case THREE.ZeroSlopeEnding:
                    // f'(tN) = 0
                    iNext = i1;
                    tNext = 2 * t1 - t0;
                    break;
                case THREE.WrapAroundEnding:
                    // use the other end of the curve
                    iNext = 1;
                    tNext = t1 + pp[1] - pp[0];
                    break;
                default: // ZeroCurvatureEnding
                    // f''(tN) = 0, a.k.a. Natural Spline
                    iNext = i1 - 1;
                    tNext = t0;
                    break;
            }
        }
        else
            tNext = tNextN.Value;

        double halfDt = (t1 - t0) * 0.5;
        int stride = valueSize;
        _weightPrev = halfDt / (t0 - tPrev);
        _weightNext = halfDt / (tNext - t1);
        _offsetPrev = iPrev * stride;
        _offsetNext = iNext * stride;
    }

    protected override TypedArray interpolate_(int i1, double t0, double t, double t1)
    {
        var result = resultBuffer;
        var values = sampleValues;
        int stride = valueSize, o1 = i1 * stride, o0 = o1 - stride;
        int oP = _offsetPrev, oN = _offsetNext;
        double wP = _weightPrev, wN = _weightNext,
            p = (t - t0) / (t1 - t0), pp = p * p, ppp = pp * p;

        // evaluate polynomials
        double sP = -wP * ppp + 2 * wP * pp - wP * p;
        double s0 = (1 + wP) * ppp + (-1.5 - 2 * wP) * pp + (-0.5 + wP) * p + 1;
        double s1 = (-1 - wN) * ppp + (1.5 + wN) * pp + 0.5 * p;
        double sN = wN * ppp - wN * pp;

        // combine data linearly
        for (int i = 0; i != stride; ++i)
            result[i] = sP * values[oP + i] + s0 * values[o0 + i] + s1 * values[o1 + i] + sN * values[oN + i];
        return result;
    }
}

/// <summary>three.js <c>QuaternionLinearInterpolant</c>: spherical linear interpolation of quaternions.</summary>
public class QuaternionLinearInterpolant : Interpolant
{
    public QuaternionLinearInterpolant(TypedArray parameterPositions, TypedArray sampleValues, int sampleSize, TypedArray? resultBuffer = null)
        : base(parameterPositions, sampleValues, sampleSize, resultBuffer) { }

    protected override TypedArray interpolate_(int i1, double t0, double t, double t1)
    {
        var result = resultBuffer;
        var values = sampleValues;
        int stride = valueSize;
        double alpha = (t - t0) / (t1 - t0);
        int offset = i1 * stride;
        for (int end = offset + stride; offset != end; offset += 4)
            AnimArr.SlerpFlat(result, 0, values, offset - stride, values, offset, alpha);
        return result;
    }
}

/// <summary>three.js <c>BezierInterpolant</c> (r186): cubic Bézier segments from per-key in/out tangents
/// (<c>[time, value]</c> pairs per component); falls back to linear without tangents.</summary>
public class BezierInterpolant : Interpolant
{
    public TypedArray? inTangents, outTangents;

    public BezierInterpolant(TypedArray parameterPositions, TypedArray sampleValues, int sampleSize, TypedArray? resultBuffer = null)
        : base(parameterPositions, sampleValues, sampleSize, resultBuffer) { }

    protected override TypedArray interpolate_(int i1, double t0, double t, double t1)
    {
        var result = resultBuffer;
        var values = sampleValues;
        int stride = valueSize, offset1 = i1 * stride, offset0 = offset1 - stride;
        var inT = inTangents;
        var outT = outTangents;

        // If no tangent data, fall back to linear interpolation
        if (inT == null || outT == null)
        {
            double weight1 = (t - t0) / (t1 - t0), weight0 = 1 - weight1;
            for (int i = 0; i != stride; ++i)
                result[i] = values[offset0 + i] * weight0 + values[offset1 + i] * weight1;
            return result;
        }

        int tangentStride = stride * 2, i0 = i1 - 1;
        for (int i = 0; i != stride; ++i)
        {
            double v0 = values[offset0 + i], v1 = values[offset1 + i];
            // outTangent of previous keyframe (C0)
            int outTangentOffset = i0 * tangentStride + i * 2;
            double c0x = outT[outTangentOffset], c0y = outT[outTangentOffset + 1];
            // inTangent of current keyframe (C1)
            int inTangentOffset = i1 * tangentStride + i * 2;
            double c1x = inT[inTangentOffset], c1y = inT[inTangentOffset + 1];
            // Find the curve parameter s where the Bezier X(s) matches t, then evaluate Y(s)
            double s = SolveBezierParameter(t, t0, c0x, c1x, t1);
            result[i] = CubicBezier(s, v0, c0y, c1y, v1);
        }
        return result;
    }

    private static double CubicBezier(double s, double p0, double p1, double p2, double p3)
    {
        double k = 1 - s;
        return k * k * k * p0 + 3 * k * k * s * p1 + 3 * k * s * s * p2 + s * s * s * p3;
    }

    private static double CubicBezierSlope(double s, double p0, double p1, double p2, double p3)
    {
        double k = 1 - s;
        return 3 * k * k * (p1 - p0) + 6 * k * s * (p2 - p1) + 3 * s * s * (p3 - p2);
    }

    private static double SolveBezierParameter(double x, double x0, double x1, double x2, double x3)
    {
        double s = (x - x0) / (x3 - x0);
        for (int i = 0; i < 8; i++)
        {
            double error = CubicBezier(s, x0, x1, x2, x3) - x;
            if (System.Math.Abs(error) < 1e-10)
                break;
            double slope = CubicBezierSlope(s, x0, x1, x2, x3);
            if (System.Math.Abs(slope) < 1e-10)
                break;
            s = JsMath.max(0, JsMath.min(1, s - error / slope));
        }
        return s;
    }
}

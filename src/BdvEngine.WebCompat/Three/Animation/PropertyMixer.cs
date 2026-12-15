namespace BdvEngine.Three;

/// <summary>
/// three.js <c>PropertyMixer</c>: buffered scene-graph property that allows weighted accumulation (lerp for numbers,
/// slerp for quaternions, select for bools / strings, plus additive layers).
/// <para>Buffer layout: [ incoming | accu0 | accu1 | orig | addAccu | (optional work) ]. Interpolators write into
/// the incoming region; accu0 and accu1 alternate between frames so the previous result can be compared to detect
/// changes; orig holds the original state of the property.</para>
/// </summary>
public class PropertyMixer
{
    private enum MixKind
    {
        Lerp, Slerp, Select
    }

    public PropertyBinding binding;
    public int valueSize;
    /// <summary>Float64Array, or a <see cref="JsArray"/> for 'bool' / 'string' tracks.</summary>
    public TypedArray buffer;
    public double cumulativeWeight;
    public double cumulativeWeightAdditive;
    public int useCount;
    public int referenceCount;
    /// <summary>Index in the mixer's binding cache (three's ad-hoc <c>_cacheIndex</c>).</summary>
    internal int? _cacheIndex;

    private readonly MixKind _kind;
    private readonly int _workIndex;
    private readonly int _origIndex = 3;
    private readonly int _addIndex = 4;

    public PropertyMixer(PropertyBinding binding, string typeName, int valueSize)
    {
        this.binding = binding;
        this.valueSize = valueSize;
        switch (typeName)
        {
            case "quaternion":
                _kind = MixKind.Slerp;
                buffer = new Float64Array(valueSize * 6);
                _workIndex = 5;
                break;
            case "string":
            case "bool":
                _kind = MixKind.Select;
                buffer = new JsArray(valueSize * 5);
                break;
            default:
                _kind = MixKind.Lerp;
                buffer = new Float64Array(valueSize * 5);
                break;
        }
    }

    /// <summary>Accumulates data in the 'incoming' region into 'accu&lt;i&gt;'.</summary>
    public void accumulate(int accuIndex, double weight)
    {
        // note: happily accumulating nothing when weight = 0, the caller knows the weight and shouldn't have made the
        // call in the first place
        var buf = buffer;
        int stride = valueSize, offset = accuIndex * stride + stride;
        double currentWeight = cumulativeWeight;
        if (currentWeight == 0)
        {
            // accuN := incoming * weight
            for (int i = 0; i != stride; ++i)
                AnimArr.Copy(buf, offset + i, buf, i);
            currentWeight = weight;
        }
        else
        {
            // accuN := accuN + incoming * weight
            currentWeight += weight;
            double mix = weight / currentWeight;
            _mixBufferRegion(buf, offset, 0, mix, stride);
        }
        cumulativeWeight = currentWeight;
    }

    /// <summary>Accumulates data in the 'incoming' region into 'add'.</summary>
    public void accumulateAdditive(double weight)
    {
        var buf = buffer;
        int stride = valueSize, offset = stride * _addIndex;
        if (cumulativeWeightAdditive == 0)
        {
            // add = identity
            _setIdentity();
        }
        // add := add + incoming * weight
        _mixBufferRegionAdditive(buf, offset, 0, weight, stride);
        cumulativeWeightAdditive += weight;
    }

    /// <summary>Applies the state of 'accu&lt;i&gt;' to the binding when accus differ.</summary>
    public void apply(int accuIndex)
    {
        int stride = valueSize;
        var buf = buffer;
        int offset = accuIndex * stride + stride;
        double weight = cumulativeWeight, weightAdditive = cumulativeWeightAdditive;
        var b = binding;

        cumulativeWeight = 0;
        cumulativeWeightAdditive = 0;

        if (weight < 1)
        {
            // accuN := accuN + original * ( 1 - cumulativeWeight )
            int originalValueOffset = stride * _origIndex;
            _mixBufferRegion(buf, offset, originalValueOffset, 1 - weight, stride);
        }

        if (weightAdditive > 0)
        {
            // accuN := accuN + additive accuN
            _mixBufferRegionAdditive(buf, offset, _addIndex * stride, 1, stride);
        }

        for (int i = stride, e = stride + stride; i != e; ++i)
        {
            if (AnimArr.NotEqual(buf, i, buf, i + stride))
            {
                // value has changed -> update scene graph
                b.setValue(buf, offset);
                break;
            }
        }
    }

    /// <summary>Remembers the state of the bound property and copies it to both accus.</summary>
    public void saveOriginalState()
    {
        var b = binding;
        var buf = buffer;
        int stride = valueSize, originalValueOffset = stride * _origIndex;

        b.getValue(buf, originalValueOffset);

        // accu[0..1] := orig -- initially detect changes against the original
        for (int i = stride, e = originalValueOffset; i != e; ++i)
            AnimArr.Copy(buf, i, buf, originalValueOffset + (i % stride));

        // Add to identity for additive
        _setIdentity();

        cumulativeWeight = 0;
        cumulativeWeightAdditive = 0;
    }

    /// <summary>Applies the state previously taken via <see cref="saveOriginalState"/> to the binding.</summary>
    public void restoreOriginalState()
    {
        int originalValueOffset = valueSize * 3;
        binding.setValue(buffer, originalValueOffset);
    }

    private void _setIdentity()
    {
        switch (_kind)
        {
            case MixKind.Slerp:
                _setAdditiveIdentityQuaternion();
                break;
            case MixKind.Select:
                _setAdditiveIdentityOther();
                break;
            default:
                _setAdditiveIdentityNumeric();
                break;
        }
    }

    private void _mixBufferRegion(TypedArray buf, int dstOffset, int srcOffset, double t, int stride)
    {
        switch (_kind)
        {
            case MixKind.Slerp:
                _slerp(buf, dstOffset, srcOffset, t);
                break;
            case MixKind.Select:
                _select(buf, dstOffset, srcOffset, t, stride);
                break;
            default:
                _lerp(buf, dstOffset, srcOffset, t, stride);
                break;
        }
    }

    private void _mixBufferRegionAdditive(TypedArray buf, int dstOffset, int srcOffset, double t, int stride)
    {
        switch (_kind)
        {
            case MixKind.Slerp:
                _slerpAdditive(buf, dstOffset, srcOffset, t, stride);
                break;
            case MixKind.Select:
                _select(buf, dstOffset, srcOffset, t, stride);
                break;
            default:
                _lerpAdditive(buf, dstOffset, srcOffset, t, stride);
                break;
        }
    }

    private void _setAdditiveIdentityNumeric()
    {
        int startIndex = _addIndex * valueSize, endIndex = startIndex + valueSize;
        for (int i = startIndex; i < endIndex; i++)
            buffer[i] = 0;
    }

    private void _setAdditiveIdentityQuaternion()
    {
        _setAdditiveIdentityNumeric();
        buffer[_addIndex * valueSize + 3] = 1;
    }

    private void _setAdditiveIdentityOther()
    {
        int startIndex = _origIndex * valueSize, targetIndex = _addIndex * valueSize;
        for (int i = 0; i < valueSize; i++)
            AnimArr.Copy(buffer, targetIndex + i, buffer, startIndex + i);
    }

    // mix functions

    private static void _select(TypedArray buf, int dstOffset, int srcOffset, double t, int stride)
    {
        if (t >= 0.5)
            for (int i = 0; i != stride; ++i)
                AnimArr.Copy(buf, dstOffset + i, buf, srcOffset + i);
    }

    private static void _slerp(TypedArray buf, int dstOffset, int srcOffset, double t)
    {
        AnimArr.SlerpFlat(buf, dstOffset, buf, dstOffset, buf, srcOffset, t);
    }

    private void _slerpAdditive(TypedArray buf, int dstOffset, int srcOffset, double t, int stride)
    {
        int workOffset = _workIndex * stride;
        // Store result in intermediate buffer offset
        AnimArr.MultiplyQuaternionsFlat(buf, workOffset, buf, dstOffset, buf, srcOffset);
        // Slerp to the intermediate result
        AnimArr.SlerpFlat(buf, dstOffset, buf, dstOffset, buf, workOffset, t);
    }

    private static void _lerp(TypedArray buf, int dstOffset, int srcOffset, double t, int stride)
    {
        double s = 1 - t;
        for (int i = 0; i != stride; ++i)
        {
            int j = dstOffset + i;
            buf[j] = buf[j] * s + buf[srcOffset + i] * t;
        }
    }

    private static void _lerpAdditive(TypedArray buf, int dstOffset, int srcOffset, double t, int stride)
    {
        for (int i = 0; i != stride; ++i)
        {
            int j = dstOffset + i;
            buf[j] = buf[j] + buf[srcOffset + i] * t;
        }
    }
}

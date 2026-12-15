namespace BdvEngine.Three;

/// <summary>A range of a buffer attribute to re-upload (three's <c>updateRanges</c> entry).</summary>
public class UpdateRange
{
    public int start, count;
}

/// <summary>
/// three.js <c>BufferAttribute</c>: a typed array viewed as items of <see cref="itemSize"/> components. Set
/// <see cref="needsUpdate"/> after editing <see cref="array"/> and the renderer re-uploads it.
/// </summary>
public class BufferAttribute : EventDispatcher
{
    private static int _idCount;
    public readonly int id = _idCount++;
    public string name = "";
    private TypedArray _array;
    internal float[]? _f32;
    public int itemSize;
    public int count;
    public bool normalized;
    public int usage = THREE.StaticDrawUsage;
    public readonly List<UpdateRange> updateRanges = new();
    public int gpuType = THREE.FloatType;
    public int version;
    public Action? onUploadCallback;
    public virtual bool isBufferAttribute => true;
    public virtual bool isInstancedBufferAttribute => false;

    public BufferAttribute(TypedArray array, int itemSize, bool normalized = false)
    {
        _array = array;
        _f32 = (array as Float32Array)?.array;
        this.itemSize = itemSize;
        count = array.length / itemSize;
        this.normalized = normalized;
    }
    public BufferAttribute(float[] array, int itemSize, bool normalized = false) : this(new Float32Array(array), itemSize, normalized) { }

    /// <summary>The backing typed array (JS <c>attribute.array</c>).</summary>
    public TypedArray array
    {
        get => _array;
        set
        {
            _array = value;
            _f32 = (value as Float32Array)?.array;
            count = value.length / itemSize;
        }
    }
    /// <summary>The raw float storage when the array is a Float32Array (fast path for bulk code), else null.</summary>
    public float[]? FloatArray => _f32;

    public bool needsUpdate
    {
        set
        {
            if (value)
                version++;
        }
    }
    public BufferAttribute setUsage(int value)
    {
        usage = value;
        return this;
    }
    public void addUpdateRange(int start, int count) => updateRanges.Add(new UpdateRange { start = start, count = count });
    public void clearUpdateRanges() => updateRanges.Clear();

    public virtual BufferAttribute copy(BufferAttribute source)
    {
        name = source.name;
        array = source._array.Clone();
        itemSize = source.itemSize;
        count = source.count;
        normalized = source.normalized;
        usage = source.usage;
        gpuType = source.gpuType;
        return this;
    }
    public BufferAttribute copyAt(int index1, BufferAttribute attribute, int index2)
    {
        index1 *= itemSize;
        index2 *= attribute.itemSize;
        for (int i = 0; i < itemSize; i++)
            _array[index1 + i] = attribute._array[index2 + i];
        return this;
    }
    public BufferAttribute copyArray(IList<double> src)
    {
        _array.set(src);
        return this;
    }
    public BufferAttribute copyArray(TypedArray src)
    {
        _array.set(src);
        return this;
    }
    public BufferAttribute applyMatrix3(Matrix3 m)
    {
        if (itemSize == 2)
        for (int i = 0; i < count; i++)
        {
            _vector2.fromBufferAttribute(this, i).applyMatrix3(m);
            setXY(i, _vector2.x, _vector2.y);
        }
        else if (itemSize == 3)
        for (int i = 0; i < count; i++)
        {
            _vector.fromBufferAttribute(this, i).applyMatrix3(m);
            setXYZ(i, _vector.x, _vector.y, _vector.z);
        }
        return this;
    }
    public BufferAttribute applyMatrix4(Matrix4 m)
    {
        for (int i = 0; i < count; i++)
        {
            _vector.fromBufferAttribute(this, i).applyMatrix4(m);
            setXYZ(i, _vector.x, _vector.y, _vector.z);
        }
        return this;
    }
    public BufferAttribute applyNormalMatrix(Matrix3 m)
    {
        for (int i = 0; i < count; i++)
        {
            _vector.fromBufferAttribute(this, i).applyNormalMatrix(m);
            setXYZ(i, _vector.x, _vector.y, _vector.z);
        }
        return this;
    }
    public BufferAttribute transformDirection(Matrix4 m)
    {
        for (int i = 0; i < count; i++)
        {
            _vector.fromBufferAttribute(this, i).transformDirection(m);
            setXYZ(i, _vector.x, _vector.y, _vector.z);
        }
        return this;
    }
    public BufferAttribute set(IList<double> value, int offset = 0)
    {
        _array.set(value, offset);
        return this;
    }
    public BufferAttribute set(TypedArray value, int offset = 0)
    {
        _array.set(value, offset);
        return this;
    }

    private double Get(int i) => _f32 != null ? _f32[i] : _array[i];
    private void Put(int i, double v)
    {
        if (_f32 != null)
            _f32[i] = (float)v;
        else
            _array[i] = v;
    }

    public virtual double getComponent(int index, int component)
    {
        double v = Get(index * itemSize + component);
        return normalized ? MathUtils.denormalize(v, _array) : v;
    }
    public virtual BufferAttribute setComponent(int index, int component, double value)
    {
        if (normalized)
            value = MathUtils.normalize(value, _array);
        Put(index * itemSize + component, value);
        return this;
    }
    public virtual double getX(int i)
    {
        double v = Get(i * itemSize);
        return normalized ? MathUtils.denormalize(v, _array) : v;
    }
    public virtual double getY(int i)
    {
        double v = Get(i * itemSize + 1);
        return normalized ? MathUtils.denormalize(v, _array) : v;
    }
    public virtual double getZ(int i)
    {
        double v = Get(i * itemSize + 2);
        return normalized ? MathUtils.denormalize(v, _array) : v;
    }
    public virtual double getW(int i)
    {
        double v = Get(i * itemSize + 3);
        return normalized ? MathUtils.denormalize(v, _array) : v;
    }
    public virtual BufferAttribute setX(int i, double x)
    {
        if (normalized)
            x = MathUtils.normalize(x, _array);
        Put(i * itemSize, x);
        return this;
    }
    public virtual BufferAttribute setY(int i, double y)
    {
        if (normalized)
            y = MathUtils.normalize(y, _array);
        Put(i * itemSize + 1, y);
        return this;
    }
    public virtual BufferAttribute setZ(int i, double z)
    {
        if (normalized)
            z = MathUtils.normalize(z, _array);
        Put(i * itemSize + 2, z);
        return this;
    }
    public virtual BufferAttribute setW(int i, double w)
    {
        if (normalized)
            w = MathUtils.normalize(w, _array);
        Put(i * itemSize + 3, w);
        return this;
    }
    public virtual BufferAttribute setXY(int index, double x, double y)
    {
        index *= itemSize;
        if (normalized)
        {
            x = MathUtils.normalize(x, _array);
            y = MathUtils.normalize(y, _array);
        }
        Put(index, x);
        Put(index + 1, y);
        return this;
    }
    public virtual BufferAttribute setXYZ(int index, double x, double y, double z)
    {
        index *= itemSize;
        if (normalized)
        {
            x = MathUtils.normalize(x, _array);
            y = MathUtils.normalize(y, _array);
            z = MathUtils.normalize(z, _array);
        }
        Put(index, x);
        Put(index + 1, y);
        Put(index + 2, z);
        return this;
    }
    public virtual BufferAttribute setXYZW(int index, double x, double y, double z, double w)
    {
        index *= itemSize;
        if (normalized)
        {
            x = MathUtils.normalize(x, _array);
            y = MathUtils.normalize(y, _array);
            z = MathUtils.normalize(z, _array);
            w = MathUtils.normalize(w, _array);
        }
        Put(index, x);
        Put(index + 1, y);
        Put(index + 2, z);
        Put(index + 3, w);
        return this;
    }
    public BufferAttribute onUpload(Action callback)
    {
        onUploadCallback = callback;
        return this;
    }
    public virtual BufferAttribute clone() => new BufferAttribute(_array, itemSize).copy(this);
    public void dispose() => dispatchEvent(new Event("dispose"));

    protected static TypedArray ToF32(object src) => src switch
    {
        Float32Array f => new Float32Array((float[])f.array.Clone()),
        TypedArray t => new Float32Array(t),
        float[] fa => new Float32Array((float[])fa.Clone()),
        double[] da => new Float32Array(da),
        IEnumerable<double> e => new Float32Array(e),
        IEnumerable<float> e2 => new Float32Array(e2),
        int n => new Float32Array(n),
        _ => throw new ArgumentException("Float32BufferAttribute: unsupported array type " + src.GetType().Name),
    };

    private static readonly Vector3 _vector = new();
    private static readonly Vector2 _vector2 = new();
}

/// <summary>three.js <c>Float32BufferAttribute</c>: accepts a JS-style number list (<c>List&lt;double&gt;</c>,
/// <c>double[]</c>, <c>float[]</c>, any typed array) and copies it into a Float32Array.</summary>
public class Float32BufferAttribute : BufferAttribute
{
    public Float32BufferAttribute(IEnumerable<double> array, int itemSize, bool normalized = false) : base(new Float32Array(array), itemSize, normalized) { }
    public Float32BufferAttribute(double[] array, int itemSize, bool normalized = false) : base(new Float32Array(array), itemSize, normalized) { }
    public Float32BufferAttribute(float[] array, int itemSize, bool normalized = false) : base(new Float32Array((float[])array.Clone()), itemSize, normalized) { }
    public Float32BufferAttribute(TypedArray array, int itemSize, bool normalized = false) : base(ToF32(array), itemSize, normalized) { }
    public Float32BufferAttribute(int count, int itemSize, bool normalized = false) : base(new Float32Array(count), itemSize, normalized) { }
}

public class Uint16BufferAttribute : BufferAttribute
{
    public Uint16BufferAttribute(IEnumerable<double> array, int itemSize, bool normalized = false) : base(new Uint16Array(array), itemSize, normalized) { }
    public Uint16BufferAttribute(IEnumerable<int> array, int itemSize, bool normalized = false) : base(new Uint16Array(array), itemSize, normalized) { }
    public Uint16BufferAttribute(TypedArray array, int itemSize, bool normalized = false) : base(new Uint16Array(array.ToDoubleArray()), itemSize, normalized) { }
    public Uint16BufferAttribute(int count, int itemSize, bool normalized = false) : base(new Uint16Array(count), itemSize, normalized) { }
}

public class Uint32BufferAttribute : BufferAttribute
{
    public Uint32BufferAttribute(IEnumerable<double> array, int itemSize, bool normalized = false) : base(new Uint32Array(array), itemSize, normalized) { }
    public Uint32BufferAttribute(IEnumerable<int> array, int itemSize, bool normalized = false) : base(new Uint32Array(array), itemSize, normalized) { }
    public Uint32BufferAttribute(TypedArray array, int itemSize, bool normalized = false) : base(new Uint32Array(array.ToDoubleArray()), itemSize, normalized) { }
    public Uint32BufferAttribute(int count, int itemSize, bool normalized = false) : base(new Uint32Array(count), itemSize, normalized) { }
}

public class Int32BufferAttribute : BufferAttribute
{
    public Int32BufferAttribute(IEnumerable<double> array, int itemSize, bool normalized = false) : base(new Int32Array(array), itemSize, normalized) { }
    public Int32BufferAttribute(int count, int itemSize, bool normalized = false) : base(new Int32Array(count), itemSize, normalized) { }
}

public class Int16BufferAttribute : BufferAttribute
{
    public Int16BufferAttribute(IEnumerable<double> array, int itemSize, bool normalized = false) : base(new Int16Array(array), itemSize, normalized) { }
    public Int16BufferAttribute(int count, int itemSize, bool normalized = false) : base(new Int16Array(count), itemSize, normalized) { }
}

public class Uint8BufferAttribute : BufferAttribute
{
    public Uint8BufferAttribute(IEnumerable<double> array, int itemSize, bool normalized = false) : base(new Uint8Array(array), itemSize, normalized) { }
    public Uint8BufferAttribute(int count, int itemSize, bool normalized = false) : base(new Uint8Array(count), itemSize, normalized) { }
}

public class Int8BufferAttribute : BufferAttribute
{
    public Int8BufferAttribute(int count, int itemSize, bool normalized = false) : base(new Int8Array(count), itemSize, normalized) { }
}

/// <summary>three.js <c>InstancedBufferAttribute</c>: advances once per instance (per-instance data for
/// <see cref="InstancedMesh"/> — reaches the shader as an ordinary <c>attribute</c>).</summary>
public class InstancedBufferAttribute : BufferAttribute
{
    public int meshPerAttribute;
    public override bool isInstancedBufferAttribute => true;
    public InstancedBufferAttribute(TypedArray array, int itemSize, bool normalized = false, int meshPerAttribute = 1) : base(array, itemSize, normalized) => this.meshPerAttribute = meshPerAttribute;
    public InstancedBufferAttribute(float[] array, int itemSize, bool normalized = false, int meshPerAttribute = 1) : base(new Float32Array(array), itemSize, normalized) => this.meshPerAttribute = meshPerAttribute;
    public override BufferAttribute copy(BufferAttribute source)
    {
        base.copy(source);
        if (source is InstancedBufferAttribute i)
            meshPerAttribute = i.meshPerAttribute;
        return this;
    }
    public override BufferAttribute clone() => new InstancedBufferAttribute(array, itemSize).copy(this);
}

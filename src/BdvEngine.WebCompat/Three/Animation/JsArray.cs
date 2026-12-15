using System.Collections;
using System.Globalization;

namespace BdvEngine.Three;

/// <summary>
/// A plain JS <c>Array</c> (values of any type) behind the <see cref="TypedArray"/> interface. three uses it as the
/// <c>ValueBufferType</c> of <see cref="BooleanKeyframeTrack"/> / <see cref="StringKeyframeTrack"/> and as the
/// <see cref="PropertyMixer"/> buffer of 'bool' / 'string' tracks. The numeric indexer coerces like JS
/// <c>Number(x)</c>; <see cref="items"/>, <see cref="getObject"/> and <see cref="setObject"/> give the raw values.
/// </summary>
public sealed class JsArray : TypedArray, IEnumerable<object?>
{
    public readonly object?[] items;
    /// <summary>JS <c>new Array(n)</c> (holes are <c>null</c>, i.e. <c>undefined</c>).</summary>
    public JsArray(int length) => items = new object?[length];
    /// <summary>Wraps (does not copy) <paramref name="items"/>.</summary>
    public JsArray(object?[] items) => this.items = items;
    public JsArray(IEnumerable<object?> items) => this.items = items.ToArray();
    public override int length => items.Length;
    /// <summary>JS <c>Number(arr[i])</c> on read; stores the number on write.</summary>
    public override double this[int i] { get => JsNumber(items[i]); set => items[i] = value; }
    public object? getObject(int i) => items[i];
    public void setObject(int i, object? value) => items[i] = value;
    /// <summary>0: a JS Array is not a typed array (three's <c>convertArray</c> tests <c>BYTES_PER_ELEMENT</c>).</summary>
    public override int BYTES_PER_ELEMENT => 0;
    public override TypedArray CloneEmpty(int n) => new JsArray(n);
    public override TypedArray Clone() => new JsArray((object?[])items.Clone());
    public override object Raw => items;
    public JsArray slice(int start = 0, int end = int.MaxValue)
    {
        end = System.Math.Min(end, items.Length);
        if (start > end)
            start = end;
        return new JsArray(items[start..end]);
    }
    public IEnumerator<object?> GetEnumerator() => ((IEnumerable<object?>)items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => items.GetEnumerator();

    /// <summary>JS <c>Number(value)</c> (<c>null</c> plays <c>undefined</c> → NaN).</summary>
    public static double JsNumber(object? o) => o switch
    {
        null => double.NaN,
        double d => d,
        bool b => b ? 1 : 0,
        string s => s.Trim().Length == 0 ? 0 : double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN,
        float or int or uint or long or short or ushort or byte or sbyte or decimal => Convert.ToDouble(o, CultureInfo.InvariantCulture),
        _ => double.NaN,
    };

    /// <summary>JS truthiness.</summary>
    public static bool JsTruthy(object? o) => o switch
    {
        null => false,
        bool b => b,
        double d => d != 0 && !double.IsNaN(d),
        string s => s.Length != 0,
        float or int or uint or long or short or ushort or byte or sbyte or decimal => JsNumber(o) != 0,
        _ => true,
    };

    /// <summary>JS <c>a === b</c> for array elements (numbers by value with NaN unequal, everything else by Equals).</summary>
    public static bool JsStrictEquals(object? a, object? b)
    {
        if (a is double da && b is double db)
            return da == db;
        if (a is null || b is null)
            return a is null && b is null;
        if (a is string || a is bool)
            return a.Equals(b);
        return ReferenceEquals(a, b);
    }
}

/// <summary>
/// A JS-array-like constructor argument (keyframe times / values): <c>double[]</c>, <c>float[]</c>, <c>int[]</c>,
/// <c>List&lt;double&gt;</c>, any <see cref="TypedArray"/> (<see cref="Float32Array"/>, <see cref="JsArray"/>, ...),
/// <c>object[]</c>, <c>bool[]</c>, <c>string[]</c> convert implicitly; <see cref="From"/> wraps any
/// <c>IEnumerable&lt;double&gt;</c>.
/// </summary>
public sealed class JsArrayLike : IEnumerable<double>
{
    /// <summary>The wrapped array (a TypedArray, double[], float[], int[], List&lt;double&gt;, object?[], ...).</summary>
    public readonly object source;
    private JsArrayLike(object source) => this.source = source;

    public static implicit operator JsArrayLike(TypedArray a) => new(a);
    public static implicit operator JsArrayLike(double[] a) => new(a);
    public static implicit operator JsArrayLike(float[] a) => new(a);
    public static implicit operator JsArrayLike(int[] a) => new(a);
    public static implicit operator JsArrayLike(List<double> a) => new(a);
    public static implicit operator JsArrayLike(List<float> a) => new(a);
    public static implicit operator JsArrayLike(List<int> a) => new(a);
    public static implicit operator JsArrayLike(object?[] a) => new(a);
    public static implicit operator JsArrayLike(bool[] a) => new(a);
    public static implicit operator JsArrayLike(string[] a) => new(a);
    public static implicit operator JsArrayLike(List<object?> a) => new(a);
    public static implicit operator JsArrayLike(List<bool> a) => new(a);
    public static implicit operator JsArrayLike(List<string> a) => new(a);
    public static JsArrayLike From(IEnumerable<double> values) => values is JsArrayLike l ? l : new(values as double[] ?? values.ToArray());
    public static JsArrayLike FromObjects(IEnumerable<object?> values) => new(values as object?[] ?? values.ToArray());

    public int length => source switch
    {
        TypedArray t => t.length,
        Array a => a.Length,
        ICollection c => c.Count,
        _ => 0,
    };

    /// <summary>Element <paramref name="i"/> as a JS value (numbers as double).</summary>
    public object? GetObject(int i) => source switch
    {
        JsArray j => j.items[i],
        TypedArray t => t[i],
        double[] d => d[i],
        float[] f => (double)f[i],
        int[] n => (double)n[i],
        List<double> d => d[i],
        List<float> f => (double)f[i],
        List<int> n => (double)n[i],
        bool[] b => b[i],
        List<bool> b => b[i],
        string[] s => s[i],
        List<string> s => s[i],
        object?[] o => o[i] is float or int or long ? JsArray.JsNumber(o[i]) : o[i],
        List<object?> o => o[i] is float or int or long ? JsArray.JsNumber(o[i]) : o[i],
        _ => null,
    };

    public double GetNumber(int i) => source switch
    {
        TypedArray t => t[i],
        double[] d => d[i],
        float[] f => f[i],
        int[] n => n[i],
        List<double> d => d[i],
        _ => JsArray.JsNumber(GetObject(i)),
    };

    public IEnumerator<double> GetEnumerator()
    {
        int n = length;
        for (int i = 0; i < n; i++)
            yield return GetNumber(i);
    }
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>Element helpers shared by the animation system (TypedArray buffers that may be <see cref="JsArray"/>s).</summary>
internal static class AnimArr
{
    public static readonly object True = true, False = false;

    /// <summary><c>dst[di] = src[si]</c> keeping non-numeric values when both are JS Arrays.</summary>
    public static void Copy(TypedArray dst, int di, TypedArray src, int si)
    {
        if (dst is JsArray jd)
            jd.items[di] = src is JsArray js ? js.items[si] : src[si];
        else
            dst[di] = src[si];
    }

    /// <summary>JS <c>a[i] !== b[j]</c>.</summary>
    public static bool NotEqual(TypedArray a, int i, TypedArray b, int j)
    {
        if (a is JsArray ja && b is JsArray jb)
            return !JsArray.JsStrictEquals(ja.items[i], jb.items[j]);
        if (a is JsArray || b is JsArray)
        {
            object? x = a is JsArray xa ? xa.items[i] : a[i], y = b is JsArray yb ? yb.items[j] : b[j];
            return !JsArray.JsStrictEquals(x, y);
        }
        return a[i] != b[j];
    }

    /// <summary>JS <c>array.slice(start, end)</c> keeping the array type.</summary>
    public static TypedArray Slice(TypedArray a, int start, int end)
    {
        int n = a.length;
        if (start < 0)
            start = System.Math.Max(n + start, 0);
        if (end < 0)
            end = System.Math.Max(n + end, 0);
        end = System.Math.Min(end, n);
        if (start > end)
            start = end;
        switch (a)
        {
            case Float32Array f:
                return f.slice(start, end);
            case JsArray j:
                return j.slice(start, end);
            case Float64Array d:
                return new Float64Array(d.array[start..end]);
        }
        var r = a.CloneEmpty(end - start);
        for (int i = start; i < end; i++)
            r[i - start] = a[i];
        return r;
    }

    public static TypedArray Slice(TypedArray a) => Slice(a, 0, a.length);

    public static object? Get(TypedArray b, int i) => b is JsArray j ? j.items[i] : b[i];
    public static void Set(TypedArray b, int i, object? v)
    {
        if (b is JsArray j)
            j.items[i] = v;
        else
            b[i] = JsArray.JsNumber(v);
    }
    public static bool GetBool(TypedArray b, int i) => b is JsArray j ? JsArray.JsTruthy(j.items[i]) : JsArray.JsTruthy(b[i]);
    public static void SetBool(TypedArray b, int i, bool v)
    {
        if (b is JsArray j)
            j.items[i] = v ? True : False;
        else
            b[i] = v ? 1 : 0;
    }
    public static string? GetString(TypedArray b, int i)
    {
        var o = Get(b, i);
        return o switch
        {
            null => null,
            string s => s,
            double d => JsMath.NumberToString(d),
            bool x => x ? "true" : "false",
            _ => o.ToString()
        };
    }

    // three's Quaternion.slerpFlat / multiplyQuaternionsFlat over TypedArrays (identical arithmetic).
    public static void SlerpFlat(TypedArray dst, int dstOffset, TypedArray src0, int srcOffset0, TypedArray src1, int srcOffset1, double t)
    {
        double x0 = src0[srcOffset0], y0 = src0[srcOffset0 + 1], z0 = src0[srcOffset0 + 2], w0 = src0[srcOffset0 + 3];
        double x1 = src1[srcOffset1], y1 = src1[srcOffset1 + 1], z1 = src1[srcOffset1 + 2], w1 = src1[srcOffset1 + 3];
        if (w0 != w1 || x0 != x1 || y0 != y1 || z0 != z1)
        {
            double dot = x0 * x1 + y0 * y1 + z0 * z1 + w0 * w1;
            if (dot < 0)
            {
                x1 = -x1;
                y1 = -y1;
                z1 = -z1;
                w1 = -w1;
                dot = -dot;
            }
            double s = 1 - t;
            if (dot < 0.9995)
            {
                double theta = System.Math.Acos(dot), sin = System.Math.Sin(theta);
                s = System.Math.Sin(s * theta) / sin;
                t = System.Math.Sin(t * theta) / sin;
                x0 = x0 * s + x1 * t;
                y0 = y0 * s + y1 * t;
                z0 = z0 * s + z1 * t;
                w0 = w0 * s + w1 * t;
            }
            else
            {
                x0 = x0 * s + x1 * t;
                y0 = y0 * s + y1 * t;
                z0 = z0 * s + z1 * t;
                w0 = w0 * s + w1 * t;
                double f = 1 / System.Math.Sqrt(x0 * x0 + y0 * y0 + z0 * z0 + w0 * w0);
                x0 *= f;
                y0 *= f;
                z0 *= f;
                w0 *= f;
            }
        }
        dst[dstOffset] = x0;
        dst[dstOffset + 1] = y0;
        dst[dstOffset + 2] = z0;
        dst[dstOffset + 3] = w0;
    }

    public static void MultiplyQuaternionsFlat(TypedArray dst, int dstOffset, TypedArray src0, int srcOffset0, TypedArray src1, int srcOffset1)
    {
        double x0 = src0[srcOffset0], y0 = src0[srcOffset0 + 1], z0 = src0[srcOffset0 + 2], w0 = src0[srcOffset0 + 3];
        double x1 = src1[srcOffset1], y1 = src1[srcOffset1 + 1], z1 = src1[srcOffset1 + 2], w1 = src1[srcOffset1 + 3];
        dst[dstOffset] = x0 * w1 + w0 * x1 + y0 * z1 - z0 * y1;
        dst[dstOffset + 1] = y0 * w1 + w0 * y1 + z0 * x1 - x0 * z1;
        dst[dstOffset + 2] = z0 * w1 + w0 * z1 + x0 * y1 - y0 * x1;
        dst[dstOffset + 3] = w0 * w1 - x0 * x1 - y0 * y1 - z0 * z1;
    }

    public static void Warn(string message) => THREE.console.warn("THREE." + message);
    public static void Error(string message) => THREE.console.error("THREE." + message);
}

using System.Globalization;
using System.Runtime.InteropServices;

namespace BdvEngine.Three;

/// <summary>
/// JavaScript's <c>Math</c> with JS names and semantics, so ported TS code keeps compiling unchanged:
/// <code>using Math = BdvEngine.Three.JsMath;   // then Math.sin(x), Math.PI, Math.random(), Math.max(a, b, c)</code>
/// <c>round</c> rounds half up (JS), <c>random</c> is a process-wide xorshift seeded once (call
/// <see cref="seed"/> for deterministic runs), <c>min</c>/<c>max</c> take any number of arguments. The transcendental
/// functions return exactly what Chrome returns (JsMath.Exact.cs).
/// </summary>
public static partial class JsMath
{
    // 2026-11-17: the Chrome-exact transcendental functions live in BdvEngine.Core (ChromeLibm): the same bits on a dedicated
    // server, which has no three.js layer. These are the JS spellings over them.
    /// <summary>True (default): Chrome's exact bits; false: .NET's libm (BDV_JSMATH_FAST=1). See <see cref="ChromeLibm.chromeExact"/>.</summary>
    public static bool chromeExact
    {
        get => ChromeLibm.chromeExact; set => ChromeLibm.chromeExact = value;
    }
    public static double sin(double x) => ChromeLibm.sin(x);
    public static double cos(double x) => ChromeLibm.cos(x);
    public static double tan(double x) => ChromeLibm.tan(x);
    public static double atan2(double y, double x) => ChromeLibm.atan2(y, x);
    public static double atan(double x) => ChromeLibm.atan(x);
    public static double asin(double x) => ChromeLibm.asin(x);
    public static double acos(double x) => ChromeLibm.acos(x);
    public static double exp(double x) => ChromeLibm.exp(x);
    public static double log(double x) => ChromeLibm.log(x);
    public static double log2(double x) => ChromeLibm.log2(x);
    public static double log10(double x) => ChromeLibm.log10(x);
    public static double log1p(double x) => ChromeLibm.log1p(x);
    public static double cbrt(double x) => ChromeLibm.cbrt(x);
    public static double expm1(double x) => ChromeLibm.expm1(x);
    public static double pow(double x, double y) => ChromeLibm.pow(x, y);

    public const double PI = System.Math.PI, E = System.Math.E, LN2 = 0.6931471805599453, LN10 = 2.302585092994046,
        LOG2E = 1.4426950408889634, LOG10E = 0.4342944819032518, SQRT2 = 1.4142135623730951, SQRT1_2 = 0.7071067811865476;

    public static double abs(double x) => System.Math.Abs(x);
    public static double sinh(double x) => System.Math.Sinh(x);
    public static double cosh(double x) => System.Math.Cosh(x);
    public static double tanh(double x) => System.Math.Tanh(x);
    public static double asinh(double x) => System.Math.Asinh(x);
    public static double acosh(double x) => System.Math.Acosh(x);
    public static double atanh(double x) => System.Math.Atanh(x);
    public static double sqrt(double x) => System.Math.Sqrt(x);
    public static double floor(double x) => System.Math.Floor(x);
    public static double ceil(double x) => System.Math.Ceiling(x);
    public static double trunc(double x) => System.Math.Truncate(x);
    /// <summary>JS <c>Math.round</c> exactly as V8 (Float64Round: ceil, then one down when ceil − 0.5 &gt; x): round half up,
    /// −0.5 → −0, 0.49999999999999994 → 0, values ≥ 2^52 unchanged (a plain floor(x + 0.5) gets those three wrong).</summary>
    public static double round(double x)
    {
        if (double.IsNaN(x) || double.IsInfinity(x))
            return x;
        double c = System.Math.Ceiling(x);
        return c - 0.5 > x ? c - 1 : c;
    }
    public static double sign(double x) => double.IsNaN(x) ? double.NaN : x > 0 ? 1 : x < 0 ? -1 : x;
    /// <summary>JS <c>Math.hypot</c> exactly as V8 (builtins MathHypot): any ±Infinity → Infinity, else any NaN → NaN, else
    /// every |x| normalised by the largest, the squares Kahan-summed, sqrt × max. (A plain sqrt(Σx²) differs in the last bit
    /// now and then — enough to flip pixels where painting code compares a distance against a threshold.)</summary>
    public static double hypot(params double[] v)
    {
        double max = 0;
        bool nan = false;
        foreach (var d in v)
        {
            if (double.IsNaN(d))
                nan = true;
            else
            {
                double a = System.Math.Abs(d);
                if (a > max)
                    max = a;
            }
        }
        if (double.IsPositiveInfinity(max))
            return double.PositiveInfinity;
        if (nan)
            return double.NaN;
        if (max == 0)
            return 0;
        double sum = 0, comp = 0;
        foreach (var d in v)
        {
            double n = System.Math.Abs(d) / max, summand = n * n - comp, pre = sum + summand;
            comp = (pre - sum) - summand;
            sum = pre;
        }
        return System.Math.Sqrt(sum) * max;
    }
    /// <summary><see cref="hypot(double[])"/> for two values without the params array.</summary>
    public static double hypot(double a, double b)
    {
        bool nan = double.IsNaN(a) || double.IsNaN(b);
        a = System.Math.Abs(a);
        b = System.Math.Abs(b);
        if (double.IsPositiveInfinity(a) || double.IsPositiveInfinity(b))
            return double.PositiveInfinity;
        if (nan)
            return double.NaN;
        double max = a > b ? a : b;
        if (max == 0)
            return 0;
        double n = a / max, sum = n * n, comp = (sum - 0) - n * n;
        n = b / max;
        double summand = n * n - comp;
        sum += summand;
        return System.Math.Sqrt(sum) * max;
    }
    /// <summary><see cref="hypot(double[])"/> for three values without the params array.</summary>
    public static double hypot(double a, double b, double c)
    {
        bool nan = double.IsNaN(a) || double.IsNaN(b) || double.IsNaN(c);
        a = System.Math.Abs(a);
        b = System.Math.Abs(b);
        c = System.Math.Abs(c);
        if (double.IsPositiveInfinity(a) || double.IsPositiveInfinity(b) || double.IsPositiveInfinity(c))
            return double.PositiveInfinity;
        if (nan)
            return double.NaN;
        double max = a;
        if (b > max)
            max = b;
        if (c > max)
            max = c;
        if (max == 0)
            return 0;
        double sum = 0, comp = 0, n, summand, pre;
        n = a / max;
        summand = n * n - comp;
        pre = sum + summand;
        comp = (pre - sum) - summand;
        sum = pre;
        n = b / max;
        summand = n * n - comp;
        pre = sum + summand;
        comp = (pre - sum) - summand;
        sum = pre;
        n = c / max;
        summand = n * n - comp;
        pre = sum + summand;
        sum = pre;
        return System.Math.Sqrt(sum) * max;
    }
    public static double fround(double x) => (float)x;
    // .NET's Math.Min / Math.Max are IEEE 754:2019 minimum / maximum, which is JS's Math.min / Math.max: NaN if either
    // is NaN, −0 below +0 (one fmin / fmax instruction on ARM64)
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static double min(double a, double b) => System.Math.Min(a, b);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static double max(double a, double b) => System.Math.Max(a, b);
    // 3 / 4 arguments without an argument array (Math.max(a, b, 0) in an inner loop allocated one per call — megabytes per
    // frame on the worker threads, i.e. garbage collections that pause the page too)
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static double min(double a, double b, double c) => System.Math.Min(System.Math.Min(a, b), c);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static double max(double a, double b, double c) => System.Math.Max(System.Math.Max(a, b), c);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static double min(double a, double b, double c, double d) => System.Math.Min(System.Math.Min(a, b), System.Math.Min(c, d));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static double max(double a, double b, double c, double d) => System.Math.Max(System.Math.Max(a, b), System.Math.Max(c, d));
    // any count: a span (no allocation; compiled TS calls bind here rather than to the array overload). JS semantics: NaN
    // wins, −0 < +0, no arguments → ∓Infinity
    public static double min(params ReadOnlySpan<double> v)
    {
        double m = double.PositiveInfinity;
        foreach (var d in v)
            m = System.Math.Min(m, d);
        return m;
    }
    public static double max(params ReadOnlySpan<double> v)
    {
        double m = double.NegativeInfinity;
        foreach (var d in v)
            m = System.Math.Max(m, d);
        return m;
    }
    public static double min(params double[] v) => min((ReadOnlySpan<double>)v);
    public static double max(params double[] v) => max((ReadOnlySpan<double>)v);
    public static int imul(int a, int b) => unchecked(a * b);
    public static int imul(double a, double b) => unchecked(toInt32(a) * toInt32(b));
    /// <summary>JS <c>x | 0</c> (ToInt32: truncate toward zero, wrap modulo 2^32; NaN/±Infinity → 0).</summary>
    public static int toInt32(double x) => double.IsNaN(x) || double.IsInfinity(x) ? 0 : unchecked((int)(long)(x % 4294967296.0));
    /// <summary>JS <c>x &gt;&gt;&gt; 0</c> (ToUint32).</summary>
    public static uint toUint32(double x) => unchecked((uint)toInt32(x));
    /// <summary>JS <c>x &gt;&gt;&gt; n</c> (unsigned right shift; the result is a non-negative number).</summary>
    public static double ushr(double x, int n) => toUint32(x) >> (n & 31);
    public static int clz32(double x) => System.Numerics.BitOperations.LeadingZeroCount((uint)(long)x);

    private static ulong _s = 0x9E3779B97F4A7C15UL ^ (ulong)Environment.TickCount64;
    /// <summary>Uniform in [0, 1).</summary>
    public static double random()
    {
        if (_workerRandom)
            return WorkerRandom();
        if (randomSource != null)
            return randomSource();
        _s ^= _s << 13;
        _s ^= _s >> 7;
        _s ^= _s << 17;
        return (_s >> 11) * (1.0 / 9007199254740992.0);
    }
    /// <summary>Set on a Web Worker's thread (<c>JsWorker</c>): its Math.random is its own generator, never the page's
    /// (a seeded replacement under <c>--vt</c> stays the page's stream — Chrome's harness seeds only the page — and the
    /// shared xorshift state is not thread-safe).</summary>
    [ThreadStatic] internal static bool _workerRandom;
    [ThreadStatic] private static ulong _ws;
    private static double WorkerRandom()
    {
        if (_ws == 0)
            _ws = 0x9E3779B97F4A7C15UL ^ (ulong)Environment.TickCount64 ^ ((ulong)Environment.CurrentManagedThreadId << 32);
        _ws ^= _ws << 13;
        _ws ^= _ws >> 7;
        _ws ^= _ws << 17;
        return (_ws >> 11) * (1.0 / 9007199254740992.0);
    }
    /// <summary>Replaces the generator behind <see cref="random"/> (not in JS) — e.g. a port's seeded PRNG so a run can be
    /// compared with the TS original that swapped <c>Math.random</c> the same way. null = the built-in generator.</summary>
    public static Func<double>? randomSource;
    private static readonly Func<double> _builtinRandom = BuiltinRandom;
    private static double BuiltinRandom()
    {
        _s ^= _s << 13;
        _s ^= _s >> 7;
        _s ^= _s << 17;
        return (_s >> 11) * (1.0 / 9007199254740992.0);
    }
    /// <summary>JS <c>Math.random</c> as a value: the function <see cref="random"/> calls (<see cref="randomSource"/>, else the
    /// built-in generator). Assigning it (<c>Math.random = seeded</c>) replaces the generator; assigning the built-in back
    /// restores it.</summary>
    public static Func<double> RandomFn
    {
        get => randomSource ?? _builtinRandom;
        set => randomSource = value == (Delegate)_builtinRandom ? null : value;
    }
    /// <summary>Reseed <see cref="random"/> (not in JS — for deterministic captures).</summary>
    public static void seed(ulong s) => _s = s == 0 ? 0x9E3779B97F4A7C15UL : s;

    /// <summary>JS Number → string, exactly like JS <c>String(x)</c> (shortest round-trip digits, plain notation for
    /// 1e-6 ≤ |x| &lt; 1e21, "1e-7" / "1e+21" otherwise, "0" for -0). See <see cref="JsNum.String"/>.</summary>
    public static string NumberToString(double d) => JsNum.String(d);
}

// ── typed arrays (Float32Array & co.) — the JS storage behind BufferAttribute ─────────────────

/// <summary>Base of the JS typed arrays: a fixed-length numeric array indexed with doubles, as in JS
/// (<c>arr[i] = 0.5</c> works on a Float32Array, and on a Uint16Array it truncates).</summary>
public abstract class TypedArray : BdvEngine.Js.IJsNumArray
{
    double BdvEngine.Js.IJsNumArray.length => length;
    /// <summary>JS element access by number (TS code compiled by tsnet): out of range / non-integral reads give NaN
    /// (JS undefined in arithmetic), such writes are ignored — like JS typed arrays.</summary>
    public double this[double index]
    {
        get
        {
            int i = (int)index;
            return (uint)i < (uint)length && i == index ? this[i] : double.NaN;
        }
        set
        {
            int i = (int)index;
            if ((uint)i < (uint)length && i == index)
                this[i] = value;
        }
    }
    /// <summary>JS element access by number (out of range reads NaN, i.e. undefined; writes outside are ignored, like JS).</summary>
    double BdvEngine.Js.IJsNumArray.this[double index]
    {
        get
        {
            int i = (int)index;
            return i == index && (uint)i < (uint)length ? this[i] : double.NaN;
        }
        set
        {
            int i = (int)index;
            if (i == index && (uint)i < (uint)length)
                this[i] = value;
        }
    }
    /// <summary>The canvas's <c>ImageData.data</c> is a typed array in JS: <c>new DataTexture(imageData.data, w, h)</c> (a live
    /// view over the same bytes).</summary>
    public static implicit operator TypedArray(BdvEngine.Uint8ClampedArray a) => new Uint8ClampedArray(a.Bytes);
    public abstract int length
    {
        get;
    }
    public abstract double this[int index] { get; set; }
    /// <summary>Bytes per element (JS <c>BYTES_PER_ELEMENT</c>).</summary>
    public abstract int BYTES_PER_ELEMENT
    {
        get;
    }
    public abstract TypedArray CloneEmpty(int length);
    public abstract TypedArray Clone();
    public abstract object Raw
    {
        get;
    }
    // ── views over another typed array's storage (JS: typed arrays on one ArrayBuffer). tsnet: `.buffer` is the typed array
    //    itself, so `new T(x.buffer, byteOffset, length)` addresses x's own bytes. A view with the same element type over the
    //    whole storage shares the .NET array; any other (another element size / kind, an offset, a length) is a *cross-type
    //    view*: its own array is empty and its elements are read and written in the other array's memory (live both ways). ──
    internal Array? _store;
    internal int _byteOffset, _viewLen;
    /// <summary>The typed array whose storage this one lives in (its JS <c>.buffer</c>), when created over another's buffer.</summary>
    internal TypedArray? _owner;
    /// <summary>JS <c>ta.buffer</c>: the typed array standing in for the ArrayBuffer — the array that owns the storage (for a
    /// view created over another array's buffer or a <c>subarray</c> window, that array).</summary>
    public static object BufferOf(TypedArray a) => a._owner ?? (a is TypedArrayView v ? BufferOf(v.Source) : a);
    /// <summary>JS <c>ta.byteOffset</c>: where this array starts in its <see cref="BufferOf"/>.</summary>
    public static double ByteOffsetOf(TypedArray a) => a._store != null ? a._byteOffset : a is TypedArrayView v ? ByteOffsetOf(v.Source) + v.Offset * v.BYTES_PER_ELEMENT : 0;
    /// <summary>JS <c>buffer.byteLength</c> of a <see cref="BufferOf"/> value.</summary>
    public static double BufferByteLength(object? buffer) => buffer switch
    {
        TypedArray t => StorageOf(t).bytes,
        BdvEngine.Uint8ClampedArray c => c.Bytes.Length,
        _ => throw new BdvEngine.Js.JsError.TypeError("tsnet: byteLength of a value that is not an ArrayBuffer"),
    };
    /// <summary>JS <c>buffer.slice(begin, end)</c>: a copy of those bytes (a new buffer: a Uint8Array).</summary>
    public static object BufferSlice(object? buffer, double begin = 0, double end = double.NaN)
    {
        var src = FromBuffer<Uint8Array>(buffer);
        int n = src.length;
        int Rel(double v)
        {
            double d = double.IsNaN(v) ? 0 : System.Math.Truncate(v);
            return (int)(d < 0 ? System.Math.Max(n + d, 0) : System.Math.Min(d, n));
        }
        int b = Rel(begin), e = double.IsNaN(end) ? n : Rel(end);
        var r = new Uint8Array(System.Math.Max(0, e - b));
        for (int i = 0; i < r.length; i++)
            r[i] = src[b + i];
        return r;
    }
    private protected void SetView(Array store, int byteOffset, int length)
    {
        _store = store;
        _byteOffset = byteOffset;
        _viewLen = length;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private protected ref byte ViewByte(int byteIndex)
        => ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(_store!), _byteOffset + byteIndex);
    /// <summary>True when this array lives in another array's storage (a cross-type view).</summary>
    public bool IsStorageView => _store != null;

    /// <summary>The root storage of a typed array: the .NET array its bytes live in, the byte offset and byte length.</summary>
    public static (Array store, int offset, int bytes) StorageOf(TypedArray a)
    {
        if (a._store != null)
            return (a._store, a._byteOffset, a._viewLen * a.BYTES_PER_ELEMENT);
        if (a is TypedArrayView v)
        {
            var (s, o, _) = StorageOf(v.Source);
            return (s, o + v.Offset * v.BYTES_PER_ELEMENT, v.length * v.BYTES_PER_ELEMENT);
        }
        var raw = (Array)a.Raw;
        return (raw, 0, Buffer.ByteLength(raw));
    }
    private static int BytesPerElement(Type t) => t == typeof(Float64Array) ? 8 : t == typeof(Float32Array) || t == typeof(Int32Array) || t == typeof(Uint32Array) ? 4
        : t == typeof(Int16Array) || t == typeof(Uint16Array) ? 2 : 1;
    private static double ToIndex(double v, string what)
    {
        double d = double.IsNaN(v) ? 0 : System.Math.Truncate(v);
        if (d < 0 || d > int.MaxValue)
            throw new BdvEngine.Js.JsError.RangeError("Invalid typed array " + what + ": " + BdvEngine.Js.JsNumber.ToString(v));
        return d;
    }
    /// <summary><c>new T(buffer, byteOffset?, length?)</c> where <paramref name="buffer"/> is another typed array's <c>.buffer</c>
    /// (tsnet: that array itself). Same element storage over the whole store → the new array shares the .NET array (Uint8 ↔
    /// Uint8Clamped, Int32 ↔ Uint32, Int16 ↔ Uint16, Int8 ↔ Uint8 alike); otherwise a live cross-type view. JS's RangeErrors
    /// for a misaligned offset / length or a view past the end.</summary>
    public static T FromBuffer<T>(object? buffer, double byteOffset = 0, double length = double.NaN) where T : TypedArray
    {
        if (buffer is BdvEngine.Uint8ClampedArray canvas)
            buffer = (Uint8ClampedArray)canvas;
        if (buffer is not TypedArray src)
            throw new BdvEngine.Js.JsError.TypeError("tsnet: a typed array over a buffer needs another typed array's .buffer");
        var owner = (TypedArray)BufferOf(src);
        var (store, baseOff, bytes) = StorageOf(src);
        int bpe = BytesPerElement(typeof(T));
        string name = typeof(T).Name;
        int off = (int)ToIndex(byteOffset, "offset");
        if (off % bpe != 0)
            throw new BdvEngine.Js.JsError.RangeError($"start offset of {name} should be a multiple of {bpe}");
        if (off > bytes)
            throw new BdvEngine.Js.JsError.RangeError($"Start offset {off} is outside the bounds of the buffer");
        int count;
        if (double.IsNaN(length))
        {
            if ((bytes - off) % bpe != 0)
                throw new BdvEngine.Js.JsError.RangeError($"byte length of {name} should be a multiple of {bpe}");
            count = (bytes - off) / bpe;
        }
        else
        {
            count = (int)ToIndex(length, "length");
            if ((long)off + (long)count * bpe > bytes)
                throw new BdvEngine.Js.JsError.RangeError("Invalid typed array length: " + count);
        }
        int at = baseOff + off;
        if (at == 0 && (long)count * bpe == Buffer.ByteLength(store))
        {
            // the whole store with the same element layout: share the .NET array (CLR arrays of same-size integers convert)
            TypedArray? shared = typeof(T) == typeof(Float32Array) && store is float[] f ? new Float32Array(f)
                : typeof(T) == typeof(Float64Array) && store is double[] d ? new Float64Array(d)
                : typeof(T) == typeof(Uint8Array) && store is byte[] b ? new Uint8Array(b)
                : typeof(T) == typeof(Uint8ClampedArray) && store is byte[] bc ? new Uint8ClampedArray(bc)
                : typeof(T) == typeof(Int8Array) && store is sbyte[] sb ? new Int8Array(sb)
                : typeof(T) == typeof(Uint16Array) && store is ushort[] us ? new Uint16Array(us)
                : typeof(T) == typeof(Int16Array) && store is short[] ss ? new Int16Array(ss)
                : typeof(T) == typeof(Uint32Array) && store is uint[] ui ? new Uint32Array(ui)
                : typeof(T) == typeof(Int32Array) && store is int[] ii ? new Int32Array(ii)
                : null;
            if (shared != null)
            {
                shared._owner = owner;
                return (T)shared;
            }
        }
        TypedArray view = typeof(T) == typeof(Float32Array) ? Float32Array.ViewOf(store, at, count)
            : typeof(T) == typeof(Float64Array) ? Float64Array.ViewOf(store, at, count)
            : typeof(T) == typeof(Uint8Array) ? Uint8Array.ViewOf(store, at, count)
            : typeof(T) == typeof(Uint8ClampedArray) ? Uint8ClampedArray.ViewOf(store, at, count)
            : typeof(T) == typeof(Int8Array) ? Int8Array.ViewOf(store, at, count)
            : typeof(T) == typeof(Uint16Array) ? Uint16Array.ViewOf(store, at, count)
            : typeof(T) == typeof(Int16Array) ? Int16Array.ViewOf(store, at, count)
            : typeof(T) == typeof(Uint32Array) ? Uint32Array.ViewOf(store, at, count)
            : typeof(T) == typeof(Int32Array) ? Int32Array.ViewOf(store, at, count)
            : throw new BdvEngine.Js.JsError.TypeError("tsnet: no typed array view of type " + name);
        view._owner = owner;
        return (T)view;
    }

    /// <summary>JS <c>a.subarray(begin, end)</c> with the type of <paramref name="a"/>: a live view over elements [begin, end)
    /// (negative indices count from the end) sharing a's storage.</summary>
    public static T Sub<T>(TypedArray a, double begin = 0, double end = double.NaN) where T : TypedArray
    {
        if (typeof(T) == typeof(TypedArray) || typeof(T) == typeof(TypedArrayView))
            return (T)a.subarray((int)begin, double.IsNaN(end) ? null : (int)end);
        int n = a.length;
        int Rel(double v)
        {
            double d = double.IsNaN(v) ? 0 : System.Math.Truncate(v);
            return (int)(d < 0 ? System.Math.Max(n + d, 0) : System.Math.Min(d, n));
        }
        int b = Rel(begin), e = double.IsNaN(end) ? n : Rel(end);
        return FromBuffer<T>(a, (double)b * a.BYTES_PER_ELEMENT, System.Math.Max(0, e - b));
    }

    /// <summary>JS <c>set(source, offset)</c>.</summary>
    public void set(TypedArray src, int offset = 0)
    {
        for (int i = 0; i < src.length; i++)
            this[offset + i] = src[i];
    }
    public void set(IList<double> src, int offset = 0)
    {
        for (int i = 0; i < src.Count; i++)
            this[offset + i] = src[i];
    }
    public TypedArray fill(double v, int start = 0, int end = int.MaxValue)
    {
        end = System.Math.Min(end, length);
        for (int i = start; i < end; i++)
            this[i] = v;
        return this;
    }
    /// <summary>JS <c>copyWithin(target, start, end)</c>: copy [start, end) to target inside this array (overlap-safe; negative
    /// indices count from the end).</summary>
    public TypedArray copyWithin(int target, int start, int? end = null)
    {
        int n = length;
        int to = target < 0 ? System.Math.Max(n + target, 0) : System.Math.Min(target, n);
        int from = start < 0 ? System.Math.Max(n + start, 0) : System.Math.Min(start, n);
        int fin = end is int e ? (e < 0 ? System.Math.Max(n + e, 0) : System.Math.Min(e, n)) : n;
        int count = System.Math.Min(fin - from, n - to);
        if (count <= 0)
            return this;
        if (_store == null && GetType() != typeof(TypedArrayView) && Raw is Array arr)
        {
            Array.Copy(arr, from, arr, to, count);
            return this;
        }
        if (from < to && to < from + count)
        for (int i = count - 1; i >= 0; i--)
            this[to + i] = this[from + i];
        else
        for (int i = 0; i < count; i++)
            this[to + i] = this[from + i];
        return this;
    }
    /// <summary>JS <c>subarray(begin, end)</c>: a LIVE view over [begin, end) — writes go to this array (negative
    /// indices count from the end).</summary>
    public TypedArray subarray(int begin = 0, int? end = null)
    {
        int n = length;
        int b = begin < 0 ? System.Math.Max(n + begin, 0) : System.Math.Min(begin, n);
        int e = end is int ee ? (ee < 0 ? System.Math.Max(n + ee, 0) : System.Math.Min(ee, n)) : n;
        return new TypedArrayView(this, b, System.Math.Max(0, e - b));
    }
    public double[] ToDoubleArray()
    {
        var r = new double[length];
        for (int i = 0; i < r.Length; i++)
            r[i] = this[i];
        return r;
    }
    public static double ToNumber(object? o) => o switch
    {
        double d => d,
        float f => f,
        int i => i,
        uint u => u,
        long l => l,
        short s => s,
        ushort us => us,
        byte b => b,
        sbyte sb => sb,
        bool b2 => b2 ? 1 : 0,
        decimal m => (double)m,
        null => 0,
        _ => Convert.ToDouble(o, CultureInfo.InvariantCulture),
    };
}

/// <summary>Live window into another typed array (what <see cref="TypedArray.subarray"/> returns).</summary>
public sealed class TypedArrayView : TypedArray
{
    private readonly TypedArray _src;
    private readonly int _offset, _length;
    public TypedArrayView(TypedArray src, int offset, int length)
    {
        _src = src;
        _offset = offset;
        _length = length;
    }
    /// <summary>The array this window looks into, and the element offset of the window.</summary>
    public TypedArray Source => _src;
    public int Offset => _offset;
    public override int length => _length;
    public override double this[int i] { get => _src[_offset + i]; set => _src[_offset + i] = value; }
    public override int BYTES_PER_ELEMENT => _src.BYTES_PER_ELEMENT;
    public override TypedArray CloneEmpty(int n) => _src.CloneEmpty(n);
    public override TypedArray Clone()
    {
        var c = _src.CloneEmpty(_length);
        c.set(this);
        return c;
    }
    public override object Raw => Clone().Raw;
}

public sealed class Float32Array : TypedArray
{
    /// <summary>JS element access by number (TS compiled by tsnet): out of range / non-integral reads give NaN (undefined),
    /// such writes are ignored; stores convert like JS (ToInt32 wrapping, Uint8Clamped rounding).</summary>
    public new double this[double index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            int i = (int)index;
            return (uint)i < (uint)a.Length && i == index ? a[i] : _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            int i = (int)index;
            if ((uint)i < (uint)a.Length && i == index)
            {
                double v = value;
                a[i] = (float)v;
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary>Element access by an integer index (tsnet int locals; a negative int arrives as a huge uint → out of range, like JS).</summary>
    public double this[uint index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            return index < (uint)a.Length ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), (nint)index) : _store != null && index < (uint)_viewLen ? VRef((int)index) : double.NaN;
        }   // checked just before: no second bounds check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            if (index < (uint)a.Length)
            {
                double v = value;
                a[index] = (float)v;
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary><c>ta[i] = v</c> with an int value (tsnet int expressions): no double round trip; the value of the assignment is v.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int SetI(uint index, int value)
    {
        var a = array;
        if (index < (uint)a.Length)
            a[index] = (float)value;
        else if (_store != null)
            VSet(index, value);
        return value;
    }
    /// <summary><c>ta[i] = src[j]</c> between arrays of this type: the element moves as is (an out-of-range read is undefined:
    /// stored as JS converts it); the value of the assignment is the element read (NaN for undefined).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double Move(uint i, Float32Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        return MoveSlow(i, src, j);
    }
    /// <summary><see cref="Move"/> whose value is used: an out-of-range read gives undefined (null).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double? MoveN(uint i, Float32Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        double r = MoveSlow(i, src, j);
        return j < (uint)src.length ? r : null;
    }
    public readonly float[] array;
    public Float32Array(int length) => array = new float[length];
    public Float32Array(float[] data) => array = data;
    public Float32Array(double[] data)
    {
        array = new float[data.Length];
        for (int i = 0; i < data.Length; i++)
            array[i] = (float)data[i];
    }
    public Float32Array(IEnumerable<double> data) : this(data.ToArray()) { }
    public Float32Array(IEnumerable<float> data) => array = data.ToArray();
    public Float32Array(TypedArray src)
    {
        array = new float[src.length];
        for (int i = 0; i < array.Length; i++)
            array[i] = (float)src[i];
    }
    public override int length => array.Length + _viewLen;   // a cross-type view: empty array, _viewLen elements
    public override double this[int i] { get { var a = array; return (uint)i < (uint)a.Length ? a[i] : VGetI(i); } set { var a = array; if ((uint)i < (uint)a.Length) a[i] = (float)value; else VSetI(i, value); } }
    public override int BYTES_PER_ELEMENT => 4;
    public override TypedArray CloneEmpty(int n) => new Float32Array(n);
    public override TypedArray Clone() => new Float32Array(_store == null ? (float[])array.Clone() : ViewToArray());
    /// <summary>The storage: the .NET array — for a cross-type view (<see cref="TypedArray.FromBuffer"/>) a copy of its elements.</summary>
    public override object Raw => _store == null ? array : ViewToArray();
    // ── a view over another typed array's storage with another element type / an offset (JS: a typed array on another one's
    //    ArrayBuffer): `array` is empty, elements live in the other array's memory ──
    private Float32Array(Array store, int byteOffset, int length)
    {
        array = Array.Empty<float>();
        SetView(store, byteOffset, length);
    }
    internal static Float32Array ViewOf(Array store, int byteOffset, int length) => new(store, byteOffset, length);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] private ref float VRef(int i) => ref System.Runtime.CompilerServices.Unsafe.As<byte, float>(ref ViewByte(i * sizeof(float)));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGet(double index)
    {
        int i = (int)index;
        return _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSet(double index, double v)
    {
        int i = (int)index;
        if ((uint)i < (uint)_viewLen && i == index)
            VRef(i) = (float)v;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGetI(int i) => _store != null && (uint)i < (uint)_viewLen ? VRef(i) : throw new IndexOutOfRangeException();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSetI(int i, double v)
    {
        if (_store != null && (uint)i < (uint)_viewLen)
            VRef(i) = (float)v;
        else
            throw new IndexOutOfRangeException();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double MoveSlow(uint i, Float32Array src, uint j)
    {
        double v = src[(double)j];
        this[(double)i] = v;
        return v;
    }
    private float[] ViewToArray()
    {
        var r = new float[_viewLen];
        for (int k = 0; k < r.Length; k++)
            r[k] = VRef(k);
        return r;
    }
    public static implicit operator Float32Array(float[] a) => new(a);
    public static implicit operator Float32Array(double[] a) => new(a);
    public Float32Array slice(int start = 0, int end = int.MaxValue)
    {
        var a = _store == null ? array : ViewToArray();
        end = System.Math.Min(end, a.Length);
        return new Float32Array(a[start..end]);
    }
    /// <summary>The elements as a span (a cross-type view: a live span over the other array's memory).</summary>
    public Span<float> AsSpan() => _store == null ? array : System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref VRef(0), _viewLen);
}

public sealed class Float64Array : TypedArray
{
    /// <summary>JS element access by number (TS compiled by tsnet): out of range / non-integral reads give NaN (undefined),
    /// such writes are ignored; stores convert like JS (ToInt32 wrapping, Uint8Clamped rounding).</summary>
    public new double this[double index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            int i = (int)index;
            return (uint)i < (uint)a.Length && i == index ? a[i] : _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            int i = (int)index;
            if ((uint)i < (uint)a.Length && i == index)
            {
                double v = value;
                a[i] = v;
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary>Element access by an integer index (tsnet int locals; a negative int arrives as a huge uint → out of range, like JS).</summary>
    public double this[uint index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            return index < (uint)a.Length ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), (nint)index) : _store != null && index < (uint)_viewLen ? VRef((int)index) : double.NaN;
        }   // checked just before: no second bounds check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            if (index < (uint)a.Length)
            {
                double v = value;
                a[index] = v;
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary><c>ta[i] = v</c> with an int value (tsnet int expressions): no double round trip; the value of the assignment is v.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int SetI(uint index, int value)
    {
        var a = array;
        if (index < (uint)a.Length)
            a[index] = value;
        else if (_store != null)
            VSet(index, value);
        return value;
    }
    /// <summary><c>ta[i] = src[j]</c> between arrays of this type: the element moves as is (an out-of-range read is undefined:
    /// stored as JS converts it); the value of the assignment is the element read (NaN for undefined).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double Move(uint i, Float64Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        return MoveSlow(i, src, j);
    }
    /// <summary><see cref="Move"/> whose value is used: an out-of-range read gives undefined (null).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double? MoveN(uint i, Float64Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        double r = MoveSlow(i, src, j);
        return j < (uint)src.length ? r : null;
    }
    public readonly double[] array;
    public Float64Array(int length) => array = new double[length];
    public Float64Array(double[] data) => array = data;
    public Float64Array(IEnumerable<double> data) => array = data.ToArray();
    public override int length => array.Length + _viewLen;   // a cross-type view: empty array, _viewLen elements
    public override double this[int i] { get { var a = array; return (uint)i < (uint)a.Length ? a[i] : VGetI(i); } set { var a = array; if ((uint)i < (uint)a.Length) a[i] = value; else VSetI(i, value); } }
    public override int BYTES_PER_ELEMENT => 8;
    public override TypedArray CloneEmpty(int n) => new Float64Array(n);
    public override TypedArray Clone() => new Float64Array(_store == null ? (double[])array.Clone() : ViewToArray());
    /// <summary>The storage: the .NET array — for a cross-type view (<see cref="TypedArray.FromBuffer"/>) a copy of its elements.</summary>
    public override object Raw => _store == null ? array : ViewToArray();
    // ── a view over another typed array's storage with another element type / an offset (JS: a typed array on another one's
    //    ArrayBuffer): `array` is empty, elements live in the other array's memory ──
    private Float64Array(Array store, int byteOffset, int length)
    {
        array = Array.Empty<double>();
        SetView(store, byteOffset, length);
    }
    internal static Float64Array ViewOf(Array store, int byteOffset, int length) => new(store, byteOffset, length);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] private ref double VRef(int i) => ref System.Runtime.CompilerServices.Unsafe.As<byte, double>(ref ViewByte(i * sizeof(double)));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGet(double index)
    {
        int i = (int)index;
        return _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSet(double index, double v)
    {
        int i = (int)index;
        if ((uint)i < (uint)_viewLen && i == index)
            VRef(i) = v;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGetI(int i) => _store != null && (uint)i < (uint)_viewLen ? VRef(i) : throw new IndexOutOfRangeException();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSetI(int i, double v)
    {
        if (_store != null && (uint)i < (uint)_viewLen)
            VRef(i) = v;
        else
            throw new IndexOutOfRangeException();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double MoveSlow(uint i, Float64Array src, uint j)
    {
        double v = src[(double)j];
        this[(double)i] = v;
        return v;
    }
    private double[] ViewToArray()
    {
        var r = new double[_viewLen];
        for (int k = 0; k < r.Length; k++)
            r[k] = VRef(k);
        return r;
    }
}

public sealed class Uint16Array : TypedArray
{
    /// <summary>JS element access by number (TS compiled by tsnet): out of range / non-integral reads give NaN (undefined),
    /// such writes are ignored; stores convert like JS (ToInt32 wrapping, Uint8Clamped rounding).</summary>
    public new double this[double index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            int i = (int)index;
            return (uint)i < (uint)a.Length && i == index ? a[i] : _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            int i = (int)index;
            if ((uint)i < (uint)a.Length && i == index)
            {
                double v = value;
                a[i] = unchecked((ushort)BdvEngine.Js.Js.ToInt32(v));
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary>Element access by an integer index (tsnet int locals; a negative int arrives as a huge uint → out of range, like JS).</summary>
    public double this[uint index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            return index < (uint)a.Length ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), (nint)index) : _store != null && index < (uint)_viewLen ? VRef((int)index) : double.NaN;
        }   // checked just before: no second bounds check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            if (index < (uint)a.Length)
            {
                double v = value;
                a[index] = unchecked((ushort)BdvEngine.Js.Js.ToInt32(v));
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary><c>ta[i] = v</c> with an int value (tsnet int expressions): no double round trip; the value of the assignment is v.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int SetI(uint index, int value)
    {
        var a = array;
        if (index < (uint)a.Length)
            a[index] = unchecked((ushort)value);
        else if (_store != null)
            VSet(index, value);
        return value;
    }
    /// <summary><c>ta[i] = src[j]</c> between arrays of this type: the element moves as is (an out-of-range read is undefined:
    /// stored as JS converts it); the value of the assignment is the element read (NaN for undefined).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double Move(uint i, Uint16Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        return MoveSlow(i, src, j);
    }
    /// <summary><see cref="Move"/> whose value is used: an out-of-range read gives undefined (null).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double? MoveN(uint i, Uint16Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        double r = MoveSlow(i, src, j);
        return j < (uint)src.length ? r : null;
    }
    public readonly ushort[] array;
    public Uint16Array(int length) => array = new ushort[length];
    public Uint16Array(ushort[] data) => array = data;
    public Uint16Array(IEnumerable<double> data) => array = data.Select(d => unchecked((ushort)(long)d)).ToArray();
    public Uint16Array(IEnumerable<int> data) => array = data.Select(d => unchecked((ushort)d)).ToArray();
    public override int length => array.Length + _viewLen;   // a cross-type view: empty array, _viewLen elements
    public override double this[int i] { get { var a = array; return (uint)i < (uint)a.Length ? a[i] : VGetI(i); } set { var a = array; if ((uint)i < (uint)a.Length) a[i] = unchecked((ushort)(long)value); else VSetI(i, value); } }
    public override int BYTES_PER_ELEMENT => 2;
    public override TypedArray CloneEmpty(int n) => new Uint16Array(n);
    public override TypedArray Clone() => new Uint16Array(_store == null ? (ushort[])array.Clone() : ViewToArray());
    /// <summary>The storage: the .NET array — for a cross-type view (<see cref="TypedArray.FromBuffer"/>) a copy of its elements.</summary>
    public override object Raw => _store == null ? array : ViewToArray();
    // ── a view over another typed array's storage with another element type / an offset (JS: a typed array on another one's
    //    ArrayBuffer): `array` is empty, elements live in the other array's memory ──
    private Uint16Array(Array store, int byteOffset, int length)
    {
        array = Array.Empty<ushort>();
        SetView(store, byteOffset, length);
    }
    internal static Uint16Array ViewOf(Array store, int byteOffset, int length) => new(store, byteOffset, length);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] private ref ushort VRef(int i) => ref System.Runtime.CompilerServices.Unsafe.As<byte, ushort>(ref ViewByte(i * sizeof(ushort)));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGet(double index)
    {
        int i = (int)index;
        return _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSet(double index, double v)
    {
        int i = (int)index;
        if ((uint)i < (uint)_viewLen && i == index)
            VRef(i) = unchecked((ushort)BdvEngine.Js.Js.ToInt32(v));
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGetI(int i) => _store != null && (uint)i < (uint)_viewLen ? VRef(i) : throw new IndexOutOfRangeException();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSetI(int i, double v)
    {
        if (_store != null && (uint)i < (uint)_viewLen)
            VRef(i) = unchecked((ushort)BdvEngine.Js.Js.ToInt32(v));
        else
            throw new IndexOutOfRangeException();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double MoveSlow(uint i, Uint16Array src, uint j)
    {
        double v = src[(double)j];
        this[(double)i] = v;
        return v;
    }
    private ushort[] ViewToArray()
    {
        var r = new ushort[_viewLen];
        for (int k = 0; k < r.Length; k++)
            r[k] = VRef(k);
        return r;
    }
}

public sealed class Uint32Array : TypedArray
{
    /// <summary>JS element access by number (TS compiled by tsnet): out of range / non-integral reads give NaN (undefined),
    /// such writes are ignored; stores convert like JS (ToInt32 wrapping, Uint8Clamped rounding).</summary>
    public new double this[double index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            int i = (int)index;
            return (uint)i < (uint)a.Length && i == index ? a[i] : _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            int i = (int)index;
            if ((uint)i < (uint)a.Length && i == index)
            {
                double v = value;
                a[i] = BdvEngine.Js.Js.ToUint32(v);
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary>Element access by an integer index (tsnet int locals; a negative int arrives as a huge uint → out of range, like JS).</summary>
    public double this[uint index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            return index < (uint)a.Length ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), (nint)index) : _store != null && index < (uint)_viewLen ? VRef((int)index) : double.NaN;
        }   // checked just before: no second bounds check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            if (index < (uint)a.Length)
            {
                double v = value;
                a[index] = BdvEngine.Js.Js.ToUint32(v);
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary><c>ta[i] = v</c> with an int value (tsnet int expressions): no double round trip; the value of the assignment is v.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int SetI(uint index, int value)
    {
        var a = array;
        if (index < (uint)a.Length)
            a[index] = unchecked((uint)value);
        else if (_store != null)
            VSet(index, value);
        return value;
    }
    /// <summary><c>ta[i] = src[j]</c> between arrays of this type: the element moves as is (an out-of-range read is undefined:
    /// stored as JS converts it); the value of the assignment is the element read (NaN for undefined).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double Move(uint i, Uint32Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        return MoveSlow(i, src, j);
    }
    /// <summary><see cref="Move"/> whose value is used: an out-of-range read gives undefined (null).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double? MoveN(uint i, Uint32Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        double r = MoveSlow(i, src, j);
        return j < (uint)src.length ? r : null;
    }
    public readonly uint[] array;
    public Uint32Array(int length) => array = new uint[length];
    public Uint32Array(uint[] data) => array = data;
    public Uint32Array(IEnumerable<double> data) => array = data.Select(d => unchecked((uint)(long)d)).ToArray();
    public Uint32Array(IEnumerable<int> data) => array = data.Select(d => unchecked((uint)d)).ToArray();
    public override int length => array.Length + _viewLen;   // a cross-type view: empty array, _viewLen elements
    public override double this[int i] { get { var a = array; return (uint)i < (uint)a.Length ? a[i] : VGetI(i); } set { var a = array; if ((uint)i < (uint)a.Length) a[i] = unchecked((uint)(long)value); else VSetI(i, value); } }
    public override int BYTES_PER_ELEMENT => 4;
    public override TypedArray CloneEmpty(int n) => new Uint32Array(n);
    public override TypedArray Clone() => new Uint32Array(_store == null ? (uint[])array.Clone() : ViewToArray());
    /// <summary>The storage: the .NET array — for a cross-type view (<see cref="TypedArray.FromBuffer"/>) a copy of its elements.</summary>
    public override object Raw => _store == null ? array : ViewToArray();
    // ── a view over another typed array's storage with another element type / an offset (JS: a typed array on another one's
    //    ArrayBuffer): `array` is empty, elements live in the other array's memory ──
    private Uint32Array(Array store, int byteOffset, int length)
    {
        array = Array.Empty<uint>();
        SetView(store, byteOffset, length);
    }
    internal static Uint32Array ViewOf(Array store, int byteOffset, int length) => new(store, byteOffset, length);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] private ref uint VRef(int i) => ref System.Runtime.CompilerServices.Unsafe.As<byte, uint>(ref ViewByte(i * sizeof(uint)));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGet(double index)
    {
        int i = (int)index;
        return _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSet(double index, double v)
    {
        int i = (int)index;
        if ((uint)i < (uint)_viewLen && i == index)
            VRef(i) = BdvEngine.Js.Js.ToUint32(v);
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGetI(int i) => _store != null && (uint)i < (uint)_viewLen ? VRef(i) : throw new IndexOutOfRangeException();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSetI(int i, double v)
    {
        if (_store != null && (uint)i < (uint)_viewLen)
            VRef(i) = BdvEngine.Js.Js.ToUint32(v);
        else
            throw new IndexOutOfRangeException();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double MoveSlow(uint i, Uint32Array src, uint j)
    {
        double v = src[(double)j];
        this[(double)i] = v;
        return v;
    }
    private uint[] ViewToArray()
    {
        var r = new uint[_viewLen];
        for (int k = 0; k < r.Length; k++)
            r[k] = VRef(k);
        return r;
    }
}

public sealed class Int32Array : TypedArray
{
    /// <summary>JS element access by number (TS compiled by tsnet): out of range / non-integral reads give NaN (undefined),
    /// such writes are ignored; stores convert like JS (ToInt32 wrapping, Uint8Clamped rounding).</summary>
    public new double this[double index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            int i = (int)index;
            return (uint)i < (uint)a.Length && i == index ? a[i] : _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            int i = (int)index;
            if ((uint)i < (uint)a.Length && i == index)
            {
                double v = value;
                a[i] = BdvEngine.Js.Js.ToInt32(v);
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary>Element access by an integer index (tsnet int locals; a negative int arrives as a huge uint → out of range, like JS).</summary>
    public double this[uint index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            return index < (uint)a.Length ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), (nint)index) : _store != null && index < (uint)_viewLen ? VRef((int)index) : double.NaN;
        }   // checked just before: no second bounds check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            if (index < (uint)a.Length)
            {
                double v = value;
                a[index] = BdvEngine.Js.Js.ToInt32(v);
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary><c>ta[i] = v</c> with an int value (tsnet int expressions): no double round trip; the value of the assignment is v.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int SetI(uint index, int value)
    {
        var a = array;
        if (index < (uint)a.Length)
            a[index] = value;
        else if (_store != null)
            VSet(index, value);
        return value;
    }
    /// <summary><c>ta[i] = src[j]</c> between arrays of this type: the element moves as is (an out-of-range read is undefined:
    /// stored as JS converts it); the value of the assignment is the element read (NaN for undefined).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double Move(uint i, Int32Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        return MoveSlow(i, src, j);
    }
    /// <summary><see cref="Move"/> whose value is used: an out-of-range read gives undefined (null).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double? MoveN(uint i, Int32Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        double r = MoveSlow(i, src, j);
        return j < (uint)src.length ? r : null;
    }
    public readonly int[] array;
    public Int32Array(int length) => array = new int[length];
    public Int32Array(int[] data) => array = data;
    public Int32Array(IEnumerable<double> data) => array = data.Select(d => unchecked((int)(long)d)).ToArray();
    public override int length => array.Length + _viewLen;   // a cross-type view: empty array, _viewLen elements
    public override double this[int i] { get { var a = array; return (uint)i < (uint)a.Length ? a[i] : VGetI(i); } set { var a = array; if ((uint)i < (uint)a.Length) a[i] = unchecked((int)(long)value); else VSetI(i, value); } }
    public override int BYTES_PER_ELEMENT => 4;
    public override TypedArray CloneEmpty(int n) => new Int32Array(n);
    public override TypedArray Clone() => new Int32Array(_store == null ? (int[])array.Clone() : ViewToArray());
    /// <summary>The storage: the .NET array — for a cross-type view (<see cref="TypedArray.FromBuffer"/>) a copy of its elements.</summary>
    public override object Raw => _store == null ? array : ViewToArray();
    // ── a view over another typed array's storage with another element type / an offset (JS: a typed array on another one's
    //    ArrayBuffer): `array` is empty, elements live in the other array's memory ──
    private Int32Array(Array store, int byteOffset, int length)
    {
        array = Array.Empty<int>();
        SetView(store, byteOffset, length);
    }
    internal static Int32Array ViewOf(Array store, int byteOffset, int length) => new(store, byteOffset, length);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] private ref int VRef(int i) => ref System.Runtime.CompilerServices.Unsafe.As<byte, int>(ref ViewByte(i * sizeof(int)));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGet(double index)
    {
        int i = (int)index;
        return _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSet(double index, double v)
    {
        int i = (int)index;
        if ((uint)i < (uint)_viewLen && i == index)
            VRef(i) = BdvEngine.Js.Js.ToInt32(v);
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGetI(int i) => _store != null && (uint)i < (uint)_viewLen ? VRef(i) : throw new IndexOutOfRangeException();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSetI(int i, double v)
    {
        if (_store != null && (uint)i < (uint)_viewLen)
            VRef(i) = BdvEngine.Js.Js.ToInt32(v);
        else
            throw new IndexOutOfRangeException();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double MoveSlow(uint i, Int32Array src, uint j)
    {
        double v = src[(double)j];
        this[(double)i] = v;
        return v;
    }
    private int[] ViewToArray()
    {
        var r = new int[_viewLen];
        for (int k = 0; k < r.Length; k++)
            r[k] = VRef(k);
        return r;
    }
}

public sealed class Int16Array : TypedArray
{
    /// <summary>JS element access by number (TS compiled by tsnet): out of range / non-integral reads give NaN (undefined),
    /// such writes are ignored; stores convert like JS (ToInt32 wrapping, Uint8Clamped rounding).</summary>
    public new double this[double index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            int i = (int)index;
            return (uint)i < (uint)a.Length && i == index ? a[i] : _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            int i = (int)index;
            if ((uint)i < (uint)a.Length && i == index)
            {
                double v = value;
                a[i] = unchecked((short)BdvEngine.Js.Js.ToInt32(v));
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary>Element access by an integer index (tsnet int locals; a negative int arrives as a huge uint → out of range, like JS).</summary>
    public double this[uint index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            return index < (uint)a.Length ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), (nint)index) : _store != null && index < (uint)_viewLen ? VRef((int)index) : double.NaN;
        }   // checked just before: no second bounds check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            if (index < (uint)a.Length)
            {
                double v = value;
                a[index] = unchecked((short)BdvEngine.Js.Js.ToInt32(v));
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary><c>ta[i] = v</c> with an int value (tsnet int expressions): no double round trip; the value of the assignment is v.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int SetI(uint index, int value)
    {
        var a = array;
        if (index < (uint)a.Length)
            a[index] = unchecked((short)value);
        else if (_store != null)
            VSet(index, value);
        return value;
    }
    /// <summary><c>ta[i] = src[j]</c> between arrays of this type: the element moves as is (an out-of-range read is undefined:
    /// stored as JS converts it); the value of the assignment is the element read (NaN for undefined).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double Move(uint i, Int16Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        return MoveSlow(i, src, j);
    }
    /// <summary><see cref="Move"/> whose value is used: an out-of-range read gives undefined (null).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double? MoveN(uint i, Int16Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        double r = MoveSlow(i, src, j);
        return j < (uint)src.length ? r : null;
    }
    public readonly short[] array;
    public Int16Array(int length) => array = new short[length];
    public Int16Array(short[] data) => array = data;
    public Int16Array(IEnumerable<double> data) => array = data.Select(d => unchecked((short)(long)d)).ToArray();
    public override int length => array.Length + _viewLen;   // a cross-type view: empty array, _viewLen elements
    public override double this[int i] { get { var a = array; return (uint)i < (uint)a.Length ? a[i] : VGetI(i); } set { var a = array; if ((uint)i < (uint)a.Length) a[i] = unchecked((short)(long)value); else VSetI(i, value); } }
    public override int BYTES_PER_ELEMENT => 2;
    public override TypedArray CloneEmpty(int n) => new Int16Array(n);
    public override TypedArray Clone() => new Int16Array(_store == null ? (short[])array.Clone() : ViewToArray());
    /// <summary>The storage: the .NET array — for a cross-type view (<see cref="TypedArray.FromBuffer"/>) a copy of its elements.</summary>
    public override object Raw => _store == null ? array : ViewToArray();
    // ── a view over another typed array's storage with another element type / an offset (JS: a typed array on another one's
    //    ArrayBuffer): `array` is empty, elements live in the other array's memory ──
    private Int16Array(Array store, int byteOffset, int length)
    {
        array = Array.Empty<short>();
        SetView(store, byteOffset, length);
    }
    internal static Int16Array ViewOf(Array store, int byteOffset, int length) => new(store, byteOffset, length);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] private ref short VRef(int i) => ref System.Runtime.CompilerServices.Unsafe.As<byte, short>(ref ViewByte(i * sizeof(short)));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGet(double index)
    {
        int i = (int)index;
        return _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSet(double index, double v)
    {
        int i = (int)index;
        if ((uint)i < (uint)_viewLen && i == index)
            VRef(i) = unchecked((short)BdvEngine.Js.Js.ToInt32(v));
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGetI(int i) => _store != null && (uint)i < (uint)_viewLen ? VRef(i) : throw new IndexOutOfRangeException();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSetI(int i, double v)
    {
        if (_store != null && (uint)i < (uint)_viewLen)
            VRef(i) = unchecked((short)BdvEngine.Js.Js.ToInt32(v));
        else
            throw new IndexOutOfRangeException();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double MoveSlow(uint i, Int16Array src, uint j)
    {
        double v = src[(double)j];
        this[(double)i] = v;
        return v;
    }
    private short[] ViewToArray()
    {
        var r = new short[_viewLen];
        for (int k = 0; k < r.Length; k++)
            r[k] = VRef(k);
        return r;
    }
}

public sealed class Uint8Array : TypedArray
{
    /// <summary>JS element access by number (TS compiled by tsnet): out of range / non-integral reads give NaN (undefined),
    /// such writes are ignored; stores convert like JS (ToInt32 wrapping, Uint8Clamped rounding).</summary>
    public new double this[double index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            int i = (int)index;
            return (uint)i < (uint)a.Length && i == index ? a[i] : _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            int i = (int)index;
            if ((uint)i < (uint)a.Length && i == index)
            {
                double v = value;
                a[i] = unchecked((byte)BdvEngine.Js.Js.ToInt32(v));
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary>Element access by an integer index (tsnet int locals; a negative int arrives as a huge uint → out of range, like JS).</summary>
    public double this[uint index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            return index < (uint)a.Length ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), (nint)index) : _store != null && index < (uint)_viewLen ? VRef((int)index) : double.NaN;
        }   // checked just before: no second bounds check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            if (index < (uint)a.Length)
            {
                double v = value;
                a[index] = unchecked((byte)BdvEngine.Js.Js.ToInt32(v));
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary><c>ta[i] = v</c> with an int value (tsnet int expressions): no double round trip; the value of the assignment is v.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int SetI(uint index, int value)
    {
        var a = array;
        if (index < (uint)a.Length)
            a[index] = unchecked((byte)value);
        else if (_store != null)
            VSet(index, value);
        return value;
    }
    /// <summary><c>ta[i] = src[j]</c> between arrays of this type: the element moves as is (an out-of-range read is undefined:
    /// stored as JS converts it); the value of the assignment is the element read (NaN for undefined).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double Move(uint i, Uint8Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        return MoveSlow(i, src, j);
    }
    /// <summary><see cref="Move"/> whose value is used: an out-of-range read gives undefined (null).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double? MoveN(uint i, Uint8Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        double r = MoveSlow(i, src, j);
        return j < (uint)src.length ? r : null;
    }
    public readonly byte[] array;
    public Uint8Array(int length) => array = new byte[length];
    public Uint8Array(byte[] data) => array = data;
    public Uint8Array(IEnumerable<double> data) => array = data.Select(d => unchecked((byte)(long)d)).ToArray();
    public Uint8Array(IEnumerable<int> data) => array = data.Select(d => unchecked((byte)d)).ToArray();
    public override int length => array.Length + _viewLen;   // a cross-type view: empty array, _viewLen elements
    public override double this[int i] { get { var a = array; return (uint)i < (uint)a.Length ? a[i] : VGetI(i); } set { var a = array; if ((uint)i < (uint)a.Length) a[i] = unchecked((byte)(long)value); else VSetI(i, value); } }
    public override int BYTES_PER_ELEMENT => 1;
    public override TypedArray CloneEmpty(int n) => new Uint8Array(n);
    public override TypedArray Clone() => new Uint8Array(_store == null ? (byte[])array.Clone() : ViewToArray());
    /// <summary>The storage: the .NET array — for a cross-type view (<see cref="TypedArray.FromBuffer"/>) a copy of its elements.</summary>
    public override object Raw => _store == null ? array : ViewToArray();
    // ── a view over another typed array's storage with another element type / an offset (JS: a typed array on another one's
    //    ArrayBuffer): `array` is empty, elements live in the other array's memory ──
    private Uint8Array(Array store, int byteOffset, int length)
    {
        array = Array.Empty<byte>();
        SetView(store, byteOffset, length);
    }
    internal static Uint8Array ViewOf(Array store, int byteOffset, int length) => new(store, byteOffset, length);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] private ref byte VRef(int i) => ref System.Runtime.CompilerServices.Unsafe.As<byte, byte>(ref ViewByte(i * sizeof(byte)));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGet(double index)
    {
        int i = (int)index;
        return _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSet(double index, double v)
    {
        int i = (int)index;
        if ((uint)i < (uint)_viewLen && i == index)
            VRef(i) = unchecked((byte)BdvEngine.Js.Js.ToInt32(v));
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGetI(int i) => _store != null && (uint)i < (uint)_viewLen ? VRef(i) : throw new IndexOutOfRangeException();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSetI(int i, double v)
    {
        if (_store != null && (uint)i < (uint)_viewLen)
            VRef(i) = unchecked((byte)BdvEngine.Js.Js.ToInt32(v));
        else
            throw new IndexOutOfRangeException();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double MoveSlow(uint i, Uint8Array src, uint j)
    {
        double v = src[(double)j];
        this[(double)i] = v;
        return v;
    }
    private byte[] ViewToArray()
    {
        var r = new byte[_viewLen];
        for (int k = 0; k < r.Length; k++)
            r[k] = VRef(k);
        return r;
    }
    /// <summary><c>imageData.data.set(uint8Array)</c> (a live view over the same bytes).</summary>
    public static implicit operator BdvEngine.Uint8ClampedArray(Uint8Array a) => new(a._store == null ? a.array : a.ViewToArray());
}

/// <summary>JS <c>Uint8ClampedArray</c> (canvas pixel data): writes round and clamp to 0..255.</summary>
public sealed class Uint8ClampedArray : TypedArray
{
    /// <summary>JS element access by number (TS compiled by tsnet): out of range / non-integral reads give NaN (undefined),
    /// such writes are ignored; stores convert like JS (ToInt32 wrapping, Uint8Clamped rounding).</summary>
    public new double this[double index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            int i = (int)index;
            return (uint)i < (uint)a.Length && i == index ? a[i] : _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            int i = (int)index;
            if ((uint)i < (uint)a.Length && i == index)
            {
                double v = value;
                a[i] = double.IsNaN(v) ? (byte)0 : (byte)System.Math.Clamp(System.Math.Round(v, MidpointRounding.ToEven), 0, 255);
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary>Element access by an integer index (tsnet int locals; a negative int arrives as a huge uint → out of range, like JS).</summary>
    public double this[uint index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            return index < (uint)a.Length ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), (nint)index) : _store != null && index < (uint)_viewLen ? VRef((int)index) : double.NaN;
        }   // checked just before: no second bounds check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            if (index < (uint)a.Length)
            {
                double v = value;
                a[index] = double.IsNaN(v) ? (byte)0 : (byte)System.Math.Clamp(System.Math.Round(v, MidpointRounding.ToEven), 0, 255);
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary><c>ta[i] = v</c> with an int value (tsnet int expressions): no double round trip; the value of the assignment is v.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int SetI(uint index, int value)
    {
        var a = array;
        if (index < (uint)a.Length)
            a[index] = (value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value);
        else if (_store != null)
            VSet(index, value);
        return value;
    }
    /// <summary><c>ta[i] = src[j]</c> between arrays of this type: the element moves as is (an out-of-range read is undefined:
    /// stored as JS converts it); the value of the assignment is the element read (NaN for undefined).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double Move(uint i, Uint8ClampedArray src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        return MoveSlow(i, src, j);
    }
    /// <summary><see cref="Move"/> whose value is used: an out-of-range read gives undefined (null).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double? MoveN(uint i, Uint8ClampedArray src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        double r = MoveSlow(i, src, j);
        return j < (uint)src.length ? r : null;
    }
    public readonly byte[] array;
    public Uint8ClampedArray(int length) => array = new byte[length];
    public Uint8ClampedArray(byte[] data) => array = data;
    public override int length => array.Length + _viewLen;   // a cross-type view: empty array, _viewLen elements
    public override double this[int i] { get { var a = array; return (uint)i < (uint)a.Length ? a[i] : VGetI(i); } set { var a = array; if ((uint)i < (uint)a.Length) a[i] = double.IsNaN(value) ? (byte)0 : (byte)System.Math.Clamp(System.Math.Round(value, MidpointRounding.ToEven), 0, 255); else VSetI(i, value); } }
    public override int BYTES_PER_ELEMENT => 1;
    public override TypedArray CloneEmpty(int n) => new Uint8ClampedArray(n);
    public override TypedArray Clone() => new Uint8ClampedArray(_store == null ? (byte[])array.Clone() : ViewToArray());
    /// <summary>The storage: the .NET array — for a cross-type view (<see cref="TypedArray.FromBuffer"/>) a copy of its elements.</summary>
    public override object Raw => _store == null ? array : ViewToArray();
    // ── a view over another typed array's storage with another element type / an offset (JS: a typed array on another one's
    //    ArrayBuffer): `array` is empty, elements live in the other array's memory ──
    private Uint8ClampedArray(Array store, int byteOffset, int length)
    {
        array = Array.Empty<byte>();
        SetView(store, byteOffset, length);
    }
    internal static Uint8ClampedArray ViewOf(Array store, int byteOffset, int length) => new(store, byteOffset, length);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] private ref byte VRef(int i) => ref System.Runtime.CompilerServices.Unsafe.As<byte, byte>(ref ViewByte(i * sizeof(byte)));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGet(double index)
    {
        int i = (int)index;
        return _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSet(double index, double v)
    {
        int i = (int)index;
        if ((uint)i < (uint)_viewLen && i == index)
            VRef(i) = double.IsNaN(v) ? (byte)0 : (byte)System.Math.Clamp(System.Math.Round(v, MidpointRounding.ToEven), 0, 255);
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGetI(int i) => _store != null && (uint)i < (uint)_viewLen ? VRef(i) : throw new IndexOutOfRangeException();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSetI(int i, double v)
    {
        if (_store != null && (uint)i < (uint)_viewLen)
            VRef(i) = double.IsNaN(v) ? (byte)0 : (byte)System.Math.Clamp(System.Math.Round(v, MidpointRounding.ToEven), 0, 255);
        else
            throw new IndexOutOfRangeException();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double MoveSlow(uint i, Uint8ClampedArray src, uint j)
    {
        double v = src[(double)j];
        this[(double)i] = v;
        return v;
    }
    private byte[] ViewToArray()
    {
        var r = new byte[_viewLen];
        for (int k = 0; k < r.Length; k++)
            r[k] = VRef(k);
        return r;
    }

    // ── bridge to the canvas's Uint8ClampedArray (ImageData.data): one JS type in the original, two C# types here. Both
    //    conversions are LIVE views over the same bytes, so `new DataTexture(imageData.data, w, h)`,
    //    `imageData.data.set(rgba)` and `new ImageData(rgba, w, h)` port verbatim. ──
    public static implicit operator Uint8ClampedArray(BdvEngine.Uint8ClampedArray a) => new(a.Bytes);
    public static implicit operator BdvEngine.Uint8ClampedArray(Uint8ClampedArray a) => new(a._store == null ? a.array : a.ViewToArray());
}

public sealed class Int8Array : TypedArray
{
    /// <summary>JS element access by number (TS compiled by tsnet): out of range / non-integral reads give NaN (undefined),
    /// such writes are ignored; stores convert like JS (ToInt32 wrapping, Uint8Clamped rounding).</summary>
    public new double this[double index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            int i = (int)index;
            return (uint)i < (uint)a.Length && i == index ? a[i] : _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            int i = (int)index;
            if ((uint)i < (uint)a.Length && i == index)
            {
                double v = value;
                a[i] = unchecked((sbyte)BdvEngine.Js.Js.ToInt32(v));
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary>Element access by an integer index (tsnet int locals; a negative int arrives as a huge uint → out of range, like JS).</summary>
    public double this[uint index]
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        get
        {
            var a = array;
            return index < (uint)a.Length ? System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(a), (nint)index) : _store != null && index < (uint)_viewLen ? VRef((int)index) : double.NaN;
        }   // checked just before: no second bounds check
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        set
        {
            var a = array;
            if (index < (uint)a.Length)
            {
                double v = value;
                a[index] = unchecked((sbyte)BdvEngine.Js.Js.ToInt32(v));
            }
            else if (_store != null)
                VSet(index, value);
        }
    }
    /// <summary><c>ta[i] = v</c> with an int value (tsnet int expressions): no double round trip; the value of the assignment is v.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public int SetI(uint index, int value)
    {
        var a = array;
        if (index < (uint)a.Length)
            a[index] = unchecked((sbyte)value);
        else if (_store != null)
            VSet(index, value);
        return value;
    }
    /// <summary><c>ta[i] = src[j]</c> between arrays of this type: the element moves as is (an out-of-range read is undefined:
    /// stored as JS converts it); the value of the assignment is the element read (NaN for undefined).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double Move(uint i, Int8Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        return MoveSlow(i, src, j);
    }
    /// <summary><see cref="Move"/> whose value is used: an out-of-range read gives undefined (null).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public double? MoveN(uint i, Int8Array src, uint j)
    {
        var a = array;
        var b = src.array;
        if (j < (uint)b.Length && i < (uint)a.Length)
        {
            var v = System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(b), (nint)j);
            a[i] = v;
            return v;
        }
        double r = MoveSlow(i, src, j);
        return j < (uint)src.length ? r : null;
    }
    public readonly sbyte[] array;
    public Int8Array(int length) => array = new sbyte[length];
    public Int8Array(sbyte[] data) => array = data;
    public override int length => array.Length + _viewLen;   // a cross-type view: empty array, _viewLen elements
    public override double this[int i] { get { var a = array; return (uint)i < (uint)a.Length ? a[i] : VGetI(i); } set { var a = array; if ((uint)i < (uint)a.Length) a[i] = unchecked((sbyte)(long)value); else VSetI(i, value); } }
    public override int BYTES_PER_ELEMENT => 1;
    public override TypedArray CloneEmpty(int n) => new Int8Array(n);
    public override TypedArray Clone() => new Int8Array(_store == null ? (sbyte[])array.Clone() : ViewToArray());
    /// <summary>The storage: the .NET array — for a cross-type view (<see cref="TypedArray.FromBuffer"/>) a copy of its elements.</summary>
    public override object Raw => _store == null ? array : ViewToArray();
    // ── a view over another typed array's storage with another element type / an offset (JS: a typed array on another one's
    //    ArrayBuffer): `array` is empty, elements live in the other array's memory ──
    private Int8Array(Array store, int byteOffset, int length)
    {
        array = Array.Empty<sbyte>();
        SetView(store, byteOffset, length);
    }
    internal static Int8Array ViewOf(Array store, int byteOffset, int length) => new(store, byteOffset, length);
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)] private ref sbyte VRef(int i) => ref System.Runtime.CompilerServices.Unsafe.As<byte, sbyte>(ref ViewByte(i * sizeof(sbyte)));
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGet(double index)
    {
        int i = (int)index;
        return _store != null && (uint)i < (uint)_viewLen && i == index ? VRef(i) : double.NaN;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSet(double index, double v)
    {
        int i = (int)index;
        if ((uint)i < (uint)_viewLen && i == index)
            VRef(i) = unchecked((sbyte)BdvEngine.Js.Js.ToInt32(v));
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double VGetI(int i) => _store != null && (uint)i < (uint)_viewLen ? VRef(i) : throw new IndexOutOfRangeException();
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void VSetI(int i, double v)
    {
        if (_store != null && (uint)i < (uint)_viewLen)
            VRef(i) = unchecked((sbyte)BdvEngine.Js.Js.ToInt32(v));
        else
            throw new IndexOutOfRangeException();
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private double MoveSlow(uint i, Int8Array src, uint j)
    {
        double v = src[(double)j];
        this[(double)i] = v;
        return v;
    }
    private sbyte[] ViewToArray()
    {
        var r = new sbyte[_viewLen];
        for (int k = 0; k < r.Length; k++)
            r[k] = VRef(k);
        return r;
    }
}

/// <summary>JS array conveniences for ported code: <c>arr.push(x, y, z)</c>, <c>arr.length</c>.</summary>
public static class JsArrayExtensions
{
    public static int push<T>(this List<T> list, params T[] items)
    {
        list.AddRange(items);
        return list.Count;
    }
    public static T? pop<T>(this List<T> list)
    {
        if (list.Count == 0)
            return default;
        var v = list[^1];
        list.RemoveAt(list.Count - 1);
        return v;
    }
    public static void forEach<T>(this IEnumerable<T> e, Action<T> f)
    {
        foreach (var x in e)
            f(x);
    }
    public static void forEach<T>(this IList<T> e, Action<T, int> f)
    {
        for (int i = 0; i < e.Count; i++)
            f(e[i], i);
    }
    public static int indexOf<T>(this IList<T> list, T item) => list.IndexOf(item);
    public static bool includes<T>(this IEnumerable<T> e, T item) => e.Contains(item);
    public static List<TR> map<T, TR>(this IEnumerable<T> e, Func<T, TR> f) => e.Select(f).ToList();
    public static List<T> filter<T>(this IEnumerable<T> e, Func<T, bool> f) => e.Where(f).ToList();

    extension<T>(List<T> list)
    {
        /// <summary>JS <c>array.length</c>.</summary>
        public int length => list.Count;
    }

    extension<T>(T[] arr)
    {
        /// <summary>JS <c>array.length</c>.</summary>
        public int length => arr.Length;
    }
}

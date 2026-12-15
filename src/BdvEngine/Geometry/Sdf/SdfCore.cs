using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>A conservative interval [<see cref="Lo"/>, <see cref="Hi"/>] that bounds a field over a region: every point
/// of the region evaluates to a value inside it. <see cref="Sdf"/> nodes compute these to skip empty space and to drop
/// sub-shapes that cannot change the result in a region (see <see cref="SdfMesher"/>).</summary>
public readonly record struct SdfRange(float Lo, float Hi)
{
    public bool Outside(float eps) => Lo > eps;
    public bool Inside(float eps) => Hi < -eps;
    public override string ToString() => $"[{Lo:G4}, {Hi:G4}]";
}

/// <summary>An axis-aligned box used for field bounds (the region a block of grid points or probes covers).</summary>
public readonly struct SdfBox
{
    public readonly Vector3 Min, Max;
    public SdfBox(Vector3 min, Vector3 max)
    {
        Min = min;
        Max = max;
    }
    public Vector3 Center => (Min + Max) * 0.5f;
    public Vector3 Extents => (Max - Min) * 0.5f;
    /// <summary>Half the diagonal: the furthest any point of the box is from its centre.</summary>
    public float Radius => Extents.Length();
    public SdfBox Expand(float m) => new(Min - new Vector3(m), Max + new Vector3(m));
    public bool Contains(Vector3 p) => p.X >= Min.X && p.Y >= Min.Y && p.Z >= Min.Z && p.X <= Max.X && p.Y <= Max.Y && p.Z <= Max.Z;
    public override string ToString() => $"[{Min} .. {Max}]";

    /// <summary>The AABB of this box after p → R·(p − c) (R row-major 3×3). Conservative for any R.</summary>
    internal SdfBox ToLocal(in Mat3 r, Vector3 c)
    {
        var ctr = r.Mul(Center - c);
        var e = Extents;
        var ext = new Vector3(
            MathF.Abs(r.M00) * e.X + MathF.Abs(r.M01) * e.Y + MathF.Abs(r.M02) * e.Z,
            MathF.Abs(r.M10) * e.X + MathF.Abs(r.M11) * e.Y + MathF.Abs(r.M12) * e.Z,
            MathF.Abs(r.M20) * e.X + MathF.Abs(r.M21) * e.Y + MathF.Abs(r.M22) * e.Z);
        // a hair of slack for rounding in the rotation
        ext += new Vector3(1e-6f * (1 + ext.Length()));
        return new SdfBox(ctr - ext, ctr + ext);
    }
}

/// <summary>Row-major 3×3 (local = M · world), used for primitive orientations.</summary>
internal readonly struct Mat3
{
    public readonly float M00, M01, M02, M10, M11, M12, M20, M21, M22;
    public Mat3(float m00, float m01, float m02, float m10, float m11, float m12, float m20, float m21, float m22)
    {
        M00 = m00;
        M01 = m01;
        M02 = m02;
        M10 = m10;
        M11 = m11;
        M12 = m12;
        M20 = m20;
        M21 = m21;
        M22 = m22;
    }

    public static Mat3 Identity => new(1, 0, 0, 0, 1, 0, 0, 0, 1);

    /// <summary>The inverse (= transpose) of the rotation <paramref name="q"/>: maps world offsets into the shape's frame.</summary>
    public static Mat3 InverseRotation(Quaternion q)
    {
        // System.Numerics is row-vector (world = local · M), so the column-vector rotation is R = Mᵀ and
        // local = Rᵀ · world = M · world with M read row-major.
        var m = Matrix4x4.CreateFromQuaternion(q);
        return new Mat3(m.M11, m.M12, m.M13, m.M21, m.M22, m.M23, m.M31, m.M32, m.M33);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Vector3 Mul(Vector3 v) => new(M00 * v.X + M01 * v.Y + M02 * v.Z, M10 * v.X + M11 * v.Y + M12 * v.Z, M20 * v.X + M21 * v.Y + M22 * v.Z);
}

/// <summary>Per-thread scratch memory for batched field evaluation: a stack of float chunks. Spans rented after a
/// <see cref="Mark"/> are reclaimed by <see cref="Release"/>; nothing is freed or zeroed, so steady-state evaluation does
/// not allocate.</summary>
public sealed class SdfScratch
{
    private readonly List<float[]> _chunks = new();
    private int _chunk, _top;
    [ThreadStatic] private static SdfScratch? _local;
    /// <summary>The calling thread's scratch.</summary>
    public static SdfScratch Local => _local ??= new SdfScratch();
    private static long _totalBytes;
    /// <summary>[malleus-people] Bytes of scratch chunks every thread has allocated so far (they stay with their thread).</summary>
    public static long TotalBytes => Interlocked.Read(ref _totalBytes);

    public (int Chunk, int Top) Mark => (_chunk, _top);
    public void Release((int Chunk, int Top) m)
    {
        _chunk = m.Chunk;
        _top = m.Top;
    }

    /// <summary>A span of <paramref name="n"/> floats (contents undefined) valid until the enclosing mark is released.</summary>
    public Span<float> Rent(int n)
    {
        while (true)
        {
            if (_chunk == _chunks.Count)
            {
                int len = Math.Max(1 << 16, n);
                _chunks.Add(new float[len]);
                Interlocked.Add(ref _totalBytes, len * 4L);
            }   // [malleus-people]
            var a = _chunks[_chunk];
            if (_top + n <= a.Length)
            {
                var s = a.AsSpan(_top, n);
                _top += n;
                return s;
            }
            _chunk++;
            _top = 0;
        }
    }
}

/// <summary>A batch of points in structure-of-arrays form for SIMD field evaluation. <see cref="Count"/> is a multiple
/// of <c>Vector&lt;float&gt;.Count</c> (callers pad).</summary>
public readonly ref struct SdfBatch
{
    public readonly ReadOnlySpan<float> X, Y, Z;
    public readonly SdfScratch Scratch;
    public int Count => X.Length;
    public SdfBatch(ReadOnlySpan<float> x, ReadOnlySpan<float> y, ReadOnlySpan<float> z, SdfScratch scratch)
    {
        X = x;
        Y = y;
        Z = z;
        Scratch = scratch;
    }

    /// <summary>Round <paramref name="n"/> up to a whole number of SIMD vectors.</summary>
    public static int Pad(int n)
    {
        int w = Vector<float>.Count;
        return (n + w - 1) / w * w;
    }
}

/// <summary>SIMD and interval helpers shared by the field nodes.</summary>
internal static class SdfOps
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Span<Vector<float>> V(Span<float> s) => MemoryMarshal.Cast<float, Vector<float>>(s);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<Vector<float>> V(ReadOnlySpan<float> s) => MemoryMarshal.Cast<float, Vector<float>>(s);

    /// <summary>The polynomial smooth minimum (k = blend width; k ≤ 0 = hard min). Monotone in both arguments, and
    /// exactly min(a, b) once |a − b| ≥ k — the property region pruning relies on.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SMin(float a, float b, float k)
    {
        if (k <= 0)
            return a < b ? a : b;
        float h = MathF.Max(k - MathF.Abs(a - b), 0) / k;
        return (a < b ? a : b) - h * h * k * 0.25f;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float SMax(float a, float b, float k) => -SMin(-a, -b, k);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<float> SMin(Vector<float> a, Vector<float> b, Vector<float> k, Vector<float> kq)
    {
        var h = Vector.Max(k - Vector.Abs(a - b), Vector<float>.Zero) / k;
        return Vector.Min(a, b) - h * h * kq;
    }

    /// <summary>Interval of x² over [lo, hi].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float lo, float hi) Sq(float lo, float hi)
    {
        float a = lo * lo, b = hi * hi;
        if (lo <= 0 && hi >= 0)
            return (0, MathF.Max(a, b));
        return a < b ? (a, b) : (b, a);
    }

    /// <summary>Interval of |x| over [lo, hi].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (float lo, float hi) Abs(float lo, float hi)
    {
        if (lo >= 0)
            return (lo, hi);
        if (hi <= 0)
            return (-hi, -lo);
        return (0, MathF.Max(-lo, hi));
    }

    /// <summary>Slack added to pruning comparisons so float rounding never turns an exact skip into a wrong one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Eps(float a, float b) => 2e-6f * (1 + MathF.Abs(a) + MathF.Abs(b));
}

/// <summary>
/// The hashed value noise of MALLEUS's sculpting kit (krng.ts <c>hash3</c> / <c>valueNoise3</c>): integer-lattice
/// hashes, smoothstep-interpolated, in [0, 1]. Pure and thread-safe; <see cref="Sample(ReadOnlySpan{float}, ReadOnlySpan{float}, ReadOnlySpan{float}, int, Span{float})"/>
/// evaluates a batch with SIMD. The integer arithmetic wraps exactly like the JS original, so the lattice values are
/// identical to the TypeScript kit's.
/// </summary>
public static class ValueNoise
{
    private const int C1 = 374761393, C2 = 668265263, C3 = unchecked((int)2246822519u), C4 = unchecked((int)3266489917u), CM = 1274126177;
    private const float Inv32 = 1f / 4294967296f;

    /// <summary>The lattice hash in [0, 1].</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Hash(int x, int y, int z, int seed = 0)
    {
        int h = unchecked(x * C1 + y * C2 + z * C3 + seed * C4);
        h = unchecked((h ^ (int)((uint)h >> 13)) * CM);
        return (uint)(h ^ (int)((uint)h >> 16)) * Inv32;
    }

    /// <summary>Value noise at (x, y, z) in [0, 1].</summary>
    public static float Sample(float x, float y, float z, int seed = 0)
    {
        float fx = MathF.Floor(x), fy = MathF.Floor(y), fz = MathF.Floor(z);
        int xi = (int)fx, yi = (int)fy, zi = (int)fz;
        float xf = x - fx, yf = y - fy, zf = z - fz;
        float u = xf * xf * (3 - 2 * xf), v = yf * yf * (3 - 2 * yf), w = zf * zf * (3 - 2 * zf);
        int b = unchecked(xi * C1 + yi * C2 + zi * C3 + seed * C4);
        float h000 = Mix(b), h100 = Mix(b + C1), h010 = Mix(b + C2), h110 = Mix(b + C1 + C2);
        float h001 = Mix(b + C3), h101 = Mix(b + C1 + C3), h011 = Mix(b + C2 + C3), h111 = Mix(b + C1 + C2 + C3);
        float x00 = h000 + (h100 - h000) * u, x10 = h010 + (h110 - h010) * u;
        float x01 = h001 + (h101 - h001) * u, x11 = h011 + (h111 - h011) * u;
        float y0 = x00 + (x10 - x00) * v, y1 = x01 + (x11 - x01) * v;
        return y0 + (y1 - y0) * w;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static float Mix(int h)
        {
            h = unchecked((h ^ (int)((uint)h >> 13)) * CM);
            return (uint)(h ^ (int)((uint)h >> 16)) * Inv32;
        }
    }

    public static float Sample(Vector3 p, int seed = 0) => Sample(p.X, p.Y, p.Z, seed);

    /// <summary>Batched <see cref="Sample(float, float, float, int)"/> (SIMD), scaled by <paramref name="frequency"/> per axis.
    /// All spans have the same length, a multiple of <c>Vector&lt;float&gt;.Count</c>.</summary>
    public static void Sample(ReadOnlySpan<float> x, ReadOnlySpan<float> y, ReadOnlySpan<float> z, int seed, Span<float> result,
                              float frequency = 1)
        => Sample(x, y, z, seed, result, new Vector3(frequency), accumulate: 0, scale: 1, bias: 0);

    /// <summary>result = accumulate·result + scale·(noise(p·freq) + bias), batched. The workhorse of fractal sums.</summary>
    internal static void Sample(ReadOnlySpan<float> x, ReadOnlySpan<float> y, ReadOnlySpan<float> z, int seed, Span<float> result,
                                Vector3 freq, float accumulate, float scale, float bias)
    {
        var X = SdfOps.V(x);
        var Y = SdfOps.V(y);
        var Z = SdfOps.V(z);
        var R = SdfOps.V(result);
        var fx = new Vector<float>(freq.X);
        var fy = new Vector<float>(freq.Y);
        var fz = new Vector<float>(freq.Z);
        var three = new Vector<float>(3f);
        var two = new Vector<float>(2f);
        var c1 = new Vector<int>(C1);
        var c2 = new Vector<int>(C2);
        var c3 = new Vector<int>(C3);
        var seedTerm = new Vector<int>(unchecked(seed * C4));
        var acc = new Vector<float>(accumulate);
        var sc = new Vector<float>(scale);
        var bi = new Vector<float>(bias);
        bool keep = accumulate != 0;
        for (int i = 0; i < X.Length; i++)
        {
            var px = X[i] * fx;
            var py = Y[i] * fy;
            var pz = Z[i] * fz;
            var flx = Vector.Floor(px);
            var fly = Vector.Floor(py);
            var flz = Vector.Floor(pz);
            var xf = px - flx;
            var yf = py - fly;
            var zf = pz - flz;
            var u = xf * xf * (three - two * xf);
            var v = yf * yf * (three - two * yf);
            var w = zf * zf * (three - two * zf);
            var b = Vector.ConvertToInt32(flx) * c1 + Vector.ConvertToInt32(fly) * c2 + Vector.ConvertToInt32(flz) * c3 + seedTerm;
            var h000 = Mix(b);
            var h100 = Mix(b + c1);
            var h010 = Mix(b + c2);
            var h110 = Mix(b + c1 + c2);
            var h001 = Mix(b + c3);
            var h101 = Mix(b + c1 + c3);
            var h011 = Mix(b + c2 + c3);
            var h111 = Mix(b + c1 + c2 + c3);
            var x00 = h000 + (h100 - h000) * u;
            var x10 = h010 + (h110 - h010) * u;
            var x01 = h001 + (h101 - h001) * u;
            var x11 = h011 + (h111 - h011) * u;
            var y0 = x00 + (x10 - x00) * v;
            var y1 = x01 + (x11 - x01) * v;
            var n = y0 + (y1 - y0) * w;
            R[i] = keep ? acc * R[i] + sc * (n + bi) : sc * (n + bi);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector<float> Mix(Vector<int> h)
        {
            h = (h ^ Vector.ShiftRightLogical(h, 13)) * new Vector<int>(CM);
            h ^= Vector.ShiftRightLogical(h, 16);
            return Vector.ConvertToSingle(Vector.AsVectorUInt32(h)) * new Vector<float>(Inv32);
        }
    }

    /// <summary>Fractal sum of <paramref name="octaves"/> octaves (krng.ts <c>fbm3</c>): amplitude halves and frequency
    /// doubles each octave, seeds step by 31; result in [0, 1].</summary>
    public static float Fbm(float x, float y, float z, int octaves = 4, int seed = 0)
    {
        float amp = 0.5f, freq = 1, sum = 0, norm = 0;
        for (int i = 0; i < octaves; i++)
        {
            sum += amp * Sample(x * freq, y * freq, z * freq, seed + i * 31);
            norm += amp;
            amp *= 0.5f;
            freq *= 2;
        }
        return sum / norm;
    }
}

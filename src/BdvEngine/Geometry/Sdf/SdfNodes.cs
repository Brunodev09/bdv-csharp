using System.Numerics;
using System.Runtime.CompilerServices;
using static BdvEngine.SdfOps;

namespace BdvEngine;

// The field nodes behind the Sdf factories. Primitives are generic over a struct kernel so the JIT specialises (and
// inlines) the SIMD inner loop per shape; composites evaluate their children batch by batch into scratch spans.

/// <summary>A primitive's distance function in its own frame (centre at the origin, unrotated).</summary>
internal interface ISdfKernel
{
    float Eval(float x, float y, float z);
    Vector<float> Eval(Vector<float> x, Vector<float> y, Vector<float> z);
    /// <summary>True when the kernel is an exact distance (1-Lipschitz): its range is value(centre) ± radius.</summary>
    bool Exact
    {
        get;
    }
    /// <summary>For non-exact kernels: a conservative range over a local box.</summary>
    SdfRange LocalRange(in SdfBox local);
}

internal sealed class OrientedSdf<K> : Sdf where K : struct, ISdfKernel
{
    private readonly K _k;
    private readonly Vector3 _c;
    private readonly Mat3 _r;
    private readonly bool _rot;

    public OrientedSdf(K kernel, Vector3 center, Quaternion? rotation)
    {
        _k = kernel;
        _c = center;
        _rot = rotation is { } q && (q.X != 0 || q.Y != 0 || q.Z != 0);   // any non-identity rotation, however small
        _r = _rot ? Mat3.InverseRotation(rotation!.Value) : Mat3.Identity;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Vector3 Local(Vector3 p) => _rot ? _r.Mul(p - _c) : p - _c;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p)
    {
        var l = Local(p);
        return _k.Eval(l.X, l.Y, l.Z);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        var X = V(b.X);
        var Y = V(b.Y);
        var Z = V(b.Z);
        var D = V(d);
        var cx = new Vector<float>(_c.X);
        var cy = new Vector<float>(_c.Y);
        var cz = new Vector<float>(_c.Z);
        if (!_rot)
        {
            for (int i = 0; i < D.Length; i++)
                D[i] = _k.Eval(X[i] - cx, Y[i] - cy, Z[i] - cz);
            return;
        }
        var r = _r;
        var m00 = new Vector<float>(r.M00);
        var m01 = new Vector<float>(r.M01);
        var m02 = new Vector<float>(r.M02);
        var m10 = new Vector<float>(r.M10);
        var m11 = new Vector<float>(r.M11);
        var m12 = new Vector<float>(r.M12);
        var m20 = new Vector<float>(r.M20);
        var m21 = new Vector<float>(r.M21);
        var m22 = new Vector<float>(r.M22);
        for (int i = 0; i < D.Length; i++)
        {
            var px = X[i] - cx;
            var py = Y[i] - cy;
            var pz = Z[i] - cz;
            D[i] = _k.Eval(m00 * px + m01 * py + m02 * pz, m10 * px + m11 * py + m12 * pz, m20 * px + m21 * py + m22 * pz);
        }
    }

    public override SdfRange Range(in SdfBox box)
    {
        if (_k.Exact)
        {
            float v = Distance(box.Center), r = box.Radius;
            return new SdfRange(v - r, v + r);
        }
        var local = _rot ? box.ToLocal(_r, _c) : new SdfBox(box.Min - _c, box.Max - _c);
        return _k.LocalRange(local);
    }
}

internal readonly struct SphereK : ISdfKernel
{
    private readonly float _r;
    public SphereK(float r) => _r = r;
    public bool Exact => true;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public float Eval(float x, float y, float z) => MathF.Sqrt(x * x + y * y + z * z) - _r;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public Vector<float> Eval(Vector<float> x, Vector<float> y, Vector<float> z) => Vector.SquareRoot(x * x + y * y + z * z) - new Vector<float>(_r);
    public SdfRange LocalRange(in SdfBox local) => default;
}

/// <summary>iq's ellipsoid bound: k0·(k0 − 1)/k1 with k0 = |p/r|, k1 = |p/r²|.</summary>
internal readonly struct EllipsoidK : ISdfKernel
{
    private readonly float _irx, _iry, _irz, _irx2, _iry2, _irz2, _minR, _maxR;
    public EllipsoidK(Vector3 r)
    {
        _irx = 1 / r.X;
        _iry = 1 / r.Y;
        _irz = 1 / r.Z;
        _irx2 = _irx * _irx;
        _iry2 = _iry * _iry;
        _irz2 = _irz * _irz;
        _minR = MathF.Min(r.X, MathF.Min(r.Y, r.Z));
        _maxR = MathF.Max(r.X, MathF.Max(r.Y, r.Z));
    }
    public bool Exact => false;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public float Eval(float x, float y, float z)
    {
        float a = x * _irx, b = y * _iry, c = z * _irz;
        float k0 = MathF.Sqrt(a * a + b * b + c * c);
        float d = x * _irx2, e = y * _iry2, f = z * _irz2;
        float k1 = MathF.Sqrt(d * d + e * e + f * f);
        if (k1 < 1e-9f)
            return -_minR;
        return k0 * (k0 - 1) / k1;
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public Vector<float> Eval(Vector<float> x, Vector<float> y, Vector<float> z)
    {
        var a = x * new Vector<float>(_irx);
        var b = y * new Vector<float>(_iry);
        var c = z * new Vector<float>(_irz);
        var k0 = Vector.SquareRoot(a * a + b * b + c * c);
        var d = x * new Vector<float>(_irx2);
        var e = y * new Vector<float>(_iry2);
        var f = z * new Vector<float>(_irz2);
        var k1 = Vector.SquareRoot(d * d + e * e + f * f);
        var v = k0 * (k0 - Vector<float>.One) / k1;
        return Vector.ConditionalSelect(Vector.LessThan(k1, new Vector<float>(1e-9f)), new Vector<float>(-_minR), v);
    }
    public SdfRange LocalRange(in SdfBox l)
    {
        // interval arithmetic on the formula (k0 and k1 treated independently: loose but rigorous)
        var (ax0, ax1) = Sq(l.Min.X * _irx, l.Max.X * _irx);
        var (ay0, ay1) = Sq(l.Min.Y * _iry, l.Max.Y * _iry);
        var (az0, az1) = Sq(l.Min.Z * _irz, l.Max.Z * _irz);
        float k0lo = MathF.Sqrt(ax0 + ay0 + az0), k0hi = MathF.Sqrt(ax1 + ay1 + az1);
        var (dx0, dx1) = Sq(l.Min.X * _irx2, l.Max.X * _irx2);
        var (dy0, dy1) = Sq(l.Min.Y * _iry2, l.Max.Y * _iry2);
        var (dz0, dz1) = Sq(l.Min.Z * _irz2, l.Max.Z * _irz2);
        float k1lo = MathF.Sqrt(dx0 + dy0 + dz0), k1hi = MathF.Sqrt(dx1 + dy1 + dz1);
        float glo, ghi, g0 = k0lo * (k0lo - 1), g1 = k0hi * (k0hi - 1);
        if (k0hi <= 0.5f)
        {
            glo = g1;
            ghi = g0;
        }
        else if (k0lo >= 0.5f)
        {
            glo = g0;
            ghi = g1;
        }
        else
        {
            glo = -0.25f;
            ghi = MathF.Max(g0, g1);
        }
        float lo, hi;
        if (k1lo <= 1e-9f)
        {
            lo = -_maxR;
            hi = ghi <= 0 ? MathF.Max(ghi / MathF.Max(k1hi, 1e-30f), -_minR) : float.MaxValue;
        }
        else
        {
            lo = glo >= 0 ? glo / k1hi : glo / k1lo;
            hi = ghi >= 0 ? ghi / k1lo : ghi / k1hi;
        }
        lo = MathF.Max(lo, -_maxR);   // k0/k1 ≤ max radius and k0 − 1 ≥ −1 ⇒ field ≥ −max radius
        float e = 1e-6f * (1 + MathF.Abs(lo) + MathF.Abs(hi));
        return new SdfRange(lo - e, hi + e);
    }
}

/// <summary>iq's exact round cone (tapered capsule) from the origin to <c>ba</c>.</summary>
internal readonly struct RoundConeK : ISdfKernel
{
    private readonly float _bx, _by, _bz, _l2, _ra, _rb, _rr, _a2, _il2, _sgn;
    public RoundConeK(Vector3 ba, float ra, float rb)
    {
        _bx = ba.X;
        _by = ba.Y;
        _bz = ba.Z;
        _l2 = ba.LengthSquared();
        _ra = ra;
        _rb = rb;
        _rr = ra - rb;
        _a2 = _l2 - _rr * _rr;
        _il2 = 1 / _l2;
        _sgn = _rr >= 0 ? 1 : -1;
    }
    public bool Exact => true;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public float Eval(float px, float py, float pz)
    {
        float y = px * _bx + py * _by + pz * _bz;
        float z = y - _l2;
        float qx = px * _l2 - _bx * y, qy = py * _l2 - _by * y, qz = pz * _l2 - _bz * y;
        float x2 = qx * qx + qy * qy + qz * qz;
        float y2 = y * y * _l2, z2 = z * z * _l2;
        float k = _sgn * _rr * _rr * x2;
        if ((z >= 0 ? 1 : -1) * _a2 * z2 > k)
            return MathF.Sqrt(x2 + z2) * _il2 - _rb;
        if ((y >= 0 ? 1 : -1) * _a2 * y2 < k)
            return MathF.Sqrt(x2 + y2) * _il2 - _ra;
        return (MathF.Sqrt(x2 * _a2 * _il2) + y * _rr) * _il2 - _ra;
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public Vector<float> Eval(Vector<float> px, Vector<float> py, Vector<float> pz)
    {
        var l2 = new Vector<float>(_l2);
        var bx = new Vector<float>(_bx);
        var by = new Vector<float>(_by);
        var bz = new Vector<float>(_bz);
        var y = px * bx + py * by + pz * bz;
        var z = y - l2;
        var qx = px * l2 - bx * y;
        var qy = py * l2 - by * y;
        var qz = pz * l2 - bz * y;
        var x2 = qx * qx + qy * qy + qz * qz;
        var y2 = y * y * l2;
        var z2 = z * z * l2;
        var k = new Vector<float>(_sgn * _rr * _rr) * x2;
        var a2 = new Vector<float>(_a2);
        var il2 = new Vector<float>(_il2);
        var one = Vector<float>.One;
        var mone = -one;
        var sz = Vector.ConditionalSelect(Vector.GreaterThanOrEqual(z, Vector<float>.Zero), one, mone);
        var sy = Vector.ConditionalSelect(Vector.GreaterThanOrEqual(y, Vector<float>.Zero), one, mone);
        var capB = Vector.SquareRoot(x2 + z2) * il2 - new Vector<float>(_rb);
        var capA = Vector.SquareRoot(x2 + y2) * il2 - new Vector<float>(_ra);
        var side = (Vector.SquareRoot(x2 * a2 * il2) + y * new Vector<float>(_rr)) * il2 - new Vector<float>(_ra);
        var r = Vector.ConditionalSelect(Vector.LessThan(sy * a2 * y2, k), capA, side);
        return Vector.ConditionalSelect(Vector.GreaterThan(sz * a2 * z2, k), capB, r);
    }
    public SdfRange LocalRange(in SdfBox local) => default;
}

internal readonly struct RoundBoxK : ISdfKernel
{
    private readonly float _hx, _hy, _hz, _r;
    public RoundBoxK(Vector3 half, float r)
    {
        _hx = half.X - r;
        _hy = half.Y - r;
        _hz = half.Z - r;
        _r = r;
    }
    public bool Exact => true;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public float Eval(float x, float y, float z)
    {
        float qx = MathF.Abs(x) - _hx, qy = MathF.Abs(y) - _hy, qz = MathF.Abs(z) - _hz;
        float ox = MathF.Max(qx, 0), oy = MathF.Max(qy, 0), oz = MathF.Max(qz, 0);
        return MathF.Sqrt(ox * ox + oy * oy + oz * oz) + MathF.Min(MathF.Max(qx, MathF.Max(qy, qz)), 0) - _r;
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public Vector<float> Eval(Vector<float> x, Vector<float> y, Vector<float> z)
    {
        var qx = Vector.Abs(x) - new Vector<float>(_hx);
        var qy = Vector.Abs(y) - new Vector<float>(_hy);
        var qz = Vector.Abs(z) - new Vector<float>(_hz);
        var zero = Vector<float>.Zero;
        var ox = Vector.Max(qx, zero);
        var oy = Vector.Max(qy, zero);
        var oz = Vector.Max(qz, zero);
        return Vector.SquareRoot(ox * ox + oy * oy + oz * oz) + Vector.Min(Vector.Max(qx, Vector.Max(qy, qz)), zero) - new Vector<float>(_r);
    }
    public SdfRange LocalRange(in SdfBox local) => default;
}

internal readonly struct TorusK : ISdfKernel
{
    private readonly float _R, _r;
    public TorusK(float major, float minor)
    {
        _R = major;
        _r = minor;
    }
    public bool Exact => true;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public float Eval(float x, float y, float z)
    {
        float q = MathF.Sqrt(x * x + z * z) - _R;
        return MathF.Sqrt(q * q + y * y) - _r;
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public Vector<float> Eval(Vector<float> x, Vector<float> y, Vector<float> z)
    {
        var q = Vector.SquareRoot(x * x + z * z) - new Vector<float>(_R);
        return Vector.SquareRoot(q * q + y * y) - new Vector<float>(_r);
    }
    public SdfRange LocalRange(in SdfBox local) => default;
}

/// <summary>Capped cylinder along local Y (radius r, half height h) with edge rounding.</summary>
internal readonly struct CylinderK : ISdfKernel
{
    private readonly float _r, _h, _round;
    public CylinderK(float r, float h, float round)
    {
        _r = r;
        _h = h;
        _round = round;
    }
    public bool Exact => true;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public float Eval(float x, float y, float z)
    {
        float dx = MathF.Sqrt(x * x + z * z) - _r, dy = MathF.Abs(y) - _h;
        float ox = MathF.Max(dx, 0), oy = MathF.Max(dy, 0);
        return MathF.Min(MathF.Max(dx, dy), 0) + MathF.Sqrt(ox * ox + oy * oy) - _round;
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public Vector<float> Eval(Vector<float> x, Vector<float> y, Vector<float> z)
    {
        var dx = Vector.SquareRoot(x * x + z * z) - new Vector<float>(_r);
        var dy = Vector.Abs(y) - new Vector<float>(_h);
        var zero = Vector<float>.Zero;
        var ox = Vector.Max(dx, zero);
        var oy = Vector.Max(dy, zero);
        return Vector.Min(Vector.Max(dx, dy), zero) + Vector.SquareRoot(ox * ox + oy * oy) - new Vector<float>(_round);
    }
    public SdfRange LocalRange(in SdfBox local) => default;
}

internal readonly struct PlaneK : ISdfKernel
{
    private readonly float _nx, _ny, _nz, _d;
    public PlaneK(Vector3 n, float d)
    {
        _nx = n.X;
        _ny = n.Y;
        _nz = n.Z;
        _d = d;
    }
    public bool Exact => true;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public float Eval(float x, float y, float z) => x * _nx + y * _ny + z * _nz - _d;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public Vector<float> Eval(Vector<float> x, Vector<float> y, Vector<float> z)
        => x * new Vector<float>(_nx) + y * new Vector<float>(_ny) + z * new Vector<float>(_nz) - new Vector<float>(_d);
    public SdfRange LocalRange(in SdfBox local) => default;
}

// ── composites ─────────────────────────────────────────────────────────────────────────────────

/// <summary>Ordered smooth min (union) or smooth max (intersection / subtraction) fold: d = items[0]; d = op(d, items[i], k).</summary>
internal sealed class FoldSdf : Sdf
{
    public readonly Sdf[] Items;
    public readonly float K;
    public readonly bool IsMax;

    public FoldSdf(Sdf[] items, float k, bool max)
    {
        Items = items;
        K = k;
        IsMax = max;
    }

    public override int NodeCount
    {
        get
        {
            int n = 1;
            foreach (var i in Items)
                n += i.NodeCount;
            return n;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private float Op(float a, float b) => IsMax ? SMax(a, b, K) : SMin(a, b, K);

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p)
    {
        float d = Items[0].Distance(p);
        for (int i = 1; i < Items.Length; i++)
            d = Op(d, Items[i].Distance(p));
        return d;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        Items[0].Evaluate(b, d);
        if (Items.Length == 1)
            return;
        var s = b.Scratch;
        var mark = s.Mark;
        var tmp = s.Rent(d.Length);
        var D = V(d);
        var T = V((Span<float>)tmp);
        var k = new Vector<float>(K);
        var kq = new Vector<float>(K * 0.25f);
        for (int c = 1; c < Items.Length; c++)
        {
            Items[c].Evaluate(b, tmp);
            if (K <= 0)
            {
                if (IsMax)
                for (int i = 0; i < D.Length; i++)
                    D[i] = Vector.Max(D[i], T[i]);
                else
                for (int i = 0; i < D.Length; i++)
                    D[i] = Vector.Min(D[i], T[i]);
            }
            else if (IsMax)
                for (int i = 0; i < D.Length; i++)
                {
                    var a = D[i];
                    var t = T[i];
                    var h = Vector.Max(k - Vector.Abs(a - t), Vector<float>.Zero) / k;
                    D[i] = Vector.Max(a, t) + h * h * kq;
                }
            else
                for (int i = 0; i < D.Length; i++)
                    D[i] = SMin(D[i], T[i], k, kq);
        }
        s.Release(mark);
    }

    public override SdfRange Range(in SdfBox box)
    {
        var r = Items[0].Range(box);
        float lo = r.Lo, hi = r.Hi;
        for (int i = 1; i < Items.Length; i++)
        {
            var c = Items[i].Range(box);
            lo = Op(lo, c.Lo);
            hi = Op(hi, c.Hi);
        }
        return new SdfRange(lo, hi);
    }

    public override Sdf Prune(in SdfBox box, out SdfRange range)
    {
        // Exact rewrites of the ordered fold over the box (smooth min shown; max mirrors it):
        //  · drop item i when it is ≥ the running value + k everywhere: smin returns the running value unchanged;
        //  · restart at item i when it is ≤ the running value − k everywhere: smin returns item i, erasing the prefix.
        var kept = new List<Sdf>(Items.Length);
        float lo = 0, hi = 0;
        bool changed = false;
        float k = MathF.Max(K, 0);
        for (int i = 0; i < Items.Length; i++)
        {
            var c = Items[i].Prune(box, out var r);
            if (!ReferenceEquals(c, Items[i]))
                changed = true;
            if (kept.Count == 0)
            {
                kept.Add(c);
                lo = r.Lo;
                hi = r.Hi;
                continue;
            }
            if (!IsMax)
            {
                if (r.Lo - hi >= k + Eps(r.Lo, hi))
                {
                    changed = true;
                    continue;
                }
                if (lo - r.Hi >= k + Eps(lo, r.Hi))
                {
                    changed = true;
                    kept.Clear();
                    kept.Add(c);
                    lo = r.Lo;
                    hi = r.Hi;
                    continue;
                }
            }
            else
            {
                if (lo - r.Hi >= k + Eps(lo, r.Hi))
                {
                    changed = true;
                    continue;
                }
                if (r.Lo - hi >= k + Eps(r.Lo, hi))
                {
                    changed = true;
                    kept.Clear();
                    kept.Add(c);
                    lo = r.Lo;
                    hi = r.Hi;
                    continue;
                }
            }
            kept.Add(c);
            lo = Op(lo, r.Lo);
            hi = Op(hi, r.Hi);
        }
        range = new SdfRange(lo, hi);
        if (!changed)
            return this;
        return kept.Count == 1 ? kept[0] : new FoldSdf(kept.ToArray(), K, IsMax);
    }
}

internal sealed class NegateSdf : Sdf
{
    public readonly Sdf Child;
    public NegateSdf(Sdf c) => Child = c;
    public override int NodeCount => 1 + Child.NodeCount;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p) => -Child.Distance(p);
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        Child.Evaluate(b, d);
        var D = V(d);
        for (int i = 0; i < D.Length; i++)
            D[i] = -D[i];
    }
    public override SdfRange Range(in SdfBox box)
    {
        var r = Child.Range(box);
        return new SdfRange(-r.Hi, -r.Lo);
    }
    public override Sdf Prune(in SdfBox box, out SdfRange range)
    {
        var c = Child.Prune(box, out var r);
        range = new SdfRange(-r.Hi, -r.Lo);
        return ReferenceEquals(c, Child) ? this : new NegateSdf(c);
    }
}

internal sealed class OffsetSdf : Sdf
{
    private readonly Sdf _c; private readonly float _d;
    public OffsetSdf(Sdf c, float d)
    {
        _c = c;
        _d = d;
    }
    public override int NodeCount => 1 + _c.NodeCount;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p) => _c.Distance(p) - _d;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        _c.Evaluate(b, d);
        var D = V(d);
        var o = new Vector<float>(_d);
        for (int i = 0; i < D.Length; i++)
            D[i] -= o;
    }
    public override SdfRange Range(in SdfBox box)
    {
        var r = _c.Range(box);
        return new SdfRange(r.Lo - _d, r.Hi - _d);
    }
    public override Sdf Prune(in SdfBox box, out SdfRange range)
    {
        var c = _c.Prune(box, out var r);
        range = new SdfRange(r.Lo - _d, r.Hi - _d);
        return ReferenceEquals(c, _c) ? this : new OffsetSdf(c, _d);
    }
}

internal sealed class MirrorSdf : Sdf
{
    private readonly Sdf _c; private readonly bool _x, _y, _z;
    public MirrorSdf(Sdf c, bool x, bool y, bool z)
    {
        _c = c;
        _x = x;
        _y = y;
        _z = z;
    }
    public override int NodeCount => 1 + _c.NodeCount;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p)
        => _c.Distance(new Vector3(_x ? MathF.Abs(p.X) : p.X, _y ? MathF.Abs(p.Y) : p.Y, _z ? MathF.Abs(p.Z) : p.Z));
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        var s = b.Scratch;
        var mark = s.Mark;
        ReadOnlySpan<float> x = b.X, y = b.Y, z = b.Z;
        if (_x)
            x = AbsInto(b.X, s.Rent(b.Count));
        if (_y)
            y = AbsInto(b.Y, s.Rent(b.Count));
        if (_z)
            z = AbsInto(b.Z, s.Rent(b.Count));
        _c.Evaluate(new SdfBatch(x, y, z, s), d);
        s.Release(mark);
    }
    private static ReadOnlySpan<float> AbsInto(ReadOnlySpan<float> src, Span<float> dst)
    {
        var S = V(src);
        var D = V(dst);
        for (int i = 0; i < D.Length; i++)
            D[i] = Vector.Abs(S[i]);
        return dst;
    }
    private SdfBox Fold(in SdfBox box)
    {
        var (x0, x1) = _x ? SdfOps.Abs(box.Min.X, box.Max.X) : (box.Min.X, box.Max.X);
        var (y0, y1) = _y ? SdfOps.Abs(box.Min.Y, box.Max.Y) : (box.Min.Y, box.Max.Y);
        var (z0, z1) = _z ? SdfOps.Abs(box.Min.Z, box.Max.Z) : (box.Min.Z, box.Max.Z);
        return new SdfBox(new Vector3(x0, y0, z0), new Vector3(x1, y1, z1));
    }
    public override SdfRange Range(in SdfBox box) => _c.Range(Fold(box));
    public override Sdf Prune(in SdfBox box, out SdfRange range)
    {
        var c = _c.Prune(Fold(box), out range);
        return ReferenceEquals(c, _c) ? this : new MirrorSdf(c, _x, _y, _z);
    }
}

/// <summary>f − amp·2·n/norm with n a sum of value-noise octaves centred on 0 (|displacement| ≤ amp).</summary>
internal sealed class NoiseSdf : Sdf
{
    private readonly Sdf _c; private readonly float _amp, _freq; private readonly int _seed, _oct;
    private readonly float[] _fr, _a; private readonly float _norm;
    public NoiseSdf(Sdf c, float amp, float freq, int seed, int octaves)
    {
        _c = c;
        _amp = amp;
        _freq = freq;
        _seed = seed;
        _oct = octaves;
        _fr = new float[octaves];
        _a = new float[octaves];
        double a = 1, fr = freq, norm = 0;
        for (int o = 0; o < octaves; o++)
        {
            _fr[o] = (float)fr;
            _a[o] = (float)a;
            norm += a;
            a *= 0.5;
            fr *= 2.03;
        }
        _norm = (float)norm;
    }
    public override int NodeCount => 1 + _c.NodeCount;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p)
    {
        float n = 0;
        for (int o = 0; o < _oct; o++)
            n += (ValueNoise.Sample(p.X * _fr[o], p.Y * _fr[o], p.Z * _fr[o], _seed + o * 13) - 0.5f) * _a[o];
        return _c.Distance(p) - _amp * 2 / _norm * n;   // same rounding as the batch path
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        _c.Evaluate(b, d);
        var s = b.Scratch;
        var mark = s.Mark;
        var n = s.Rent(b.Count);
        for (int o = 0; o < _oct; o++)
            ValueNoise.Sample(b.X, b.Y, b.Z, _seed + o * 13, n, new Vector3(_fr[o]), accumulate: o == 0 ? 0 : 1, scale: _a[o], bias: -0.5f);
        var D = V(d);
        var N = V(n);
        var k = new Vector<float>(_amp * 2 / _norm);
        for (int i = 0; i < D.Length; i++)
            D[i] -= k * N[i];
        s.Release(mark);
    }
    public override SdfRange Range(in SdfBox box)
    {
        var r = _c.Range(box);
        return new SdfRange(r.Lo - _amp, r.Hi + _amp);
    }
    public override Sdf Prune(in SdfBox box, out SdfRange range)
    {
        var c = _c.Prune(box, out var r);
        range = new SdfRange(r.Lo - _amp, r.Hi + _amp);
        return ReferenceEquals(c, _c) ? this : new NoiseSdf(c, _amp, _freq, _seed, _oct);
    }
}

/// <summary>Outside the bound box (beyond margin) the distance to the box; inside, the child field.</summary>
internal sealed class BoundedSdf : Sdf
{
    private readonly Sdf _c; private readonly Vector3 _min, _max; private readonly float _m;
    public BoundedSdf(Sdf c, Vector3 min, Vector3 max, float margin)
    {
        _c = c;
        _min = min;
        _max = max;
        _m = margin;
    }
    public override int NodeCount => 1 + _c.NodeCount;
    private float Outside(Vector3 p)
    {
        float dx = MathF.Max(MathF.Max(_min.X - p.X, p.X - _max.X), 0), dy = MathF.Max(MathF.Max(_min.Y - p.Y, p.Y - _max.Y), 0);
        float dz = MathF.Max(MathF.Max(_min.Z - p.Z, p.Z - _max.Z), 0);
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p)
    {
        float o = Outside(p);
        return o > _m ? o : _c.Distance(p);
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        _c.Evaluate(b, d);
        var X = V(b.X);
        var Y = V(b.Y);
        var Z = V(b.Z);
        var D = V(d);
        var mnx = new Vector<float>(_min.X);
        var mny = new Vector<float>(_min.Y);
        var mnz = new Vector<float>(_min.Z);
        var mxx = new Vector<float>(_max.X);
        var mxy = new Vector<float>(_max.Y);
        var mxz = new Vector<float>(_max.Z);
        var zero = Vector<float>.Zero;
        var m = new Vector<float>(_m);
        for (int i = 0; i < D.Length; i++)
        {
            var dx = Vector.Max(Vector.Max(mnx - X[i], X[i] - mxx), zero);
            var dy = Vector.Max(Vector.Max(mny - Y[i], Y[i] - mxy), zero);
            var dz = Vector.Max(Vector.Max(mnz - Z[i], Z[i] - mxz), zero);
            var o = Vector.SquareRoot(dx * dx + dy * dy + dz * dz);
            D[i] = Vector.ConditionalSelect(Vector.GreaterThan(o, m), o, D[i]);
        }
    }
    private (float lo, float hi) OutsideRange(in SdfBox box)
    {
        var lo = Vector3.Max(Vector3.Max(_min - box.Max, box.Min - _max), Vector3.Zero);
        var hi = Vector3.Max(Vector3.Max(_min - box.Min, box.Max - _max), Vector3.Zero);
        return (lo.Length(), hi.Length());
    }
    public override SdfRange Range(in SdfBox box)
    {
        var (olo, ohi) = OutsideRange(box);
        if (olo > _m)
            return new SdfRange(olo, ohi);
        var r = _c.Range(box);
        if (ohi <= _m)
            return r;
        return new SdfRange(MathF.Min(r.Lo, _m), MathF.Max(r.Hi, ohi));
    }
    public override Sdf Prune(in SdfBox box, out SdfRange range)
    {
        var (olo, ohi) = OutsideRange(box);
        if (olo > _m + 1e-6f)
        {
            range = new SdfRange(olo, ohi);
            return new BoundedSdf(Constant.Zero, _min, _max, -1);
        }
        var c = _c.Prune(box, out var r);
        if (ohi < _m - 1e-6f)
        {
            range = r;
            return c;
        }
        range = new SdfRange(MathF.Min(r.Lo, _m), MathF.Max(r.Hi, ohi));
        return ReferenceEquals(c, _c) ? this : new BoundedSdf(c, _min, _max, _m);
    }

    /// <summary>A constant field (only used as the never-taken branch of a pruned bound).</summary>
    private sealed class Constant : Sdf
    {
        public static readonly Constant Zero = new();
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
        public override float Distance(Vector3 p) => 0;
        [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
        public override void Evaluate(in SdfBatch b, Span<float> d) => d.Clear();
        public override SdfRange Range(in SdfBox box) => new(0, 0);
    }
}

/// <summary>Rigid motion plus uniform scale: f(p) = s · child(R⁻¹(p − t) / s).</summary>
internal sealed class TransformSdf : Sdf
{
    private readonly Sdf _c; private readonly Mat3 _inv, _m; private readonly Vector3 _t; private readonly float _s;
    private readonly Quaternion _q;
    public TransformSdf(Sdf c, Quaternion q, Vector3 t, float s)
    {
        _c = c;
        _q = q;
        _inv = Mat3.InverseRotation(q);
        _t = t;
        _s = s;
        float k = 1 / s;
        var r = _inv;
        _m = new Mat3(r.M00 * k, r.M01 * k, r.M02 * k, r.M10 * k, r.M11 * k, r.M12 * k, r.M20 * k, r.M21 * k, r.M22 * k);
    }
    public override int NodeCount => 1 + _c.NodeCount;
    private Vector3 Local(Vector3 p) => _m.Mul(p - _t);
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p)
    {
        float v = _c.Distance(Local(p));
        return _s != 1 ? v * _s : v;
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        var s = b.Scratch;
        var mark = s.Mark;
        int n = b.Count;
        var x = s.Rent(n);
        var y = s.Rent(n);
        var z = s.Rent(n);
        var X = V(b.X);
        var Y = V(b.Y);
        var Z = V(b.Z);
        var LX = V(x);
        var LY = V(y);
        var LZ = V(z);
        var r = _m;
        var m00 = new Vector<float>(r.M00);
        var m01 = new Vector<float>(r.M01);
        var m02 = new Vector<float>(r.M02);
        var m10 = new Vector<float>(r.M10);
        var m11 = new Vector<float>(r.M11);
        var m12 = new Vector<float>(r.M12);
        var m20 = new Vector<float>(r.M20);
        var m21 = new Vector<float>(r.M21);
        var m22 = new Vector<float>(r.M22);
        var tx = new Vector<float>(_t.X);
        var ty = new Vector<float>(_t.Y);
        var tz = new Vector<float>(_t.Z);
        for (int i = 0; i < LX.Length; i++)
        {
            var px = X[i] - tx;
            var py = Y[i] - ty;
            var pz = Z[i] - tz;
            LX[i] = m00 * px + m01 * py + m02 * pz;
            LY[i] = m10 * px + m11 * py + m12 * pz;
            LZ[i] = m20 * px + m21 * py + m22 * pz;
        }
        _c.Evaluate(new SdfBatch(x, y, z, s), d);
        if (_s != 1)
        {
            var D = V(d);
            var sv = new Vector<float>(_s);
            for (int i = 0; i < D.Length; i++)
                D[i] *= sv;
        }
        s.Release(mark);
    }
    private SdfBox LocalBox(in SdfBox box)
    {
        var l = box.ToLocal(_inv, _t);
        return new SdfBox(l.Min / _s, l.Max / _s);
    }
    public override SdfRange Range(in SdfBox box)
    {
        var r = _c.Range(LocalBox(box));
        return new SdfRange(r.Lo * _s, r.Hi * _s);
    }
    public override Sdf Prune(in SdfBox box, out SdfRange range)
    {
        var c = _c.Prune(LocalBox(box), out var r);
        range = new SdfRange(r.Lo * _s, r.Hi * _s);
        return ReferenceEquals(c, _c) ? this : new TransformSdf(c, _q, _t, _s);
    }
}

/// <summary>Non-uniform squash about a pivot: f(p) = factor · child((p − pivot) / scale + pivot).</summary>
internal sealed class StretchSdf : Sdf
{
    private readonly Sdf _c; private readonly Vector3 _s, _p; private readonly float _f;
    public StretchSdf(Sdf c, Vector3 scale, Vector3 pivot, float factor)
    {
        _c = c;
        _s = scale;
        _p = pivot;
        _f = factor;
    }
    public override int NodeCount => 1 + _c.NodeCount;
    private Vector3 Local(Vector3 p) => (p - _p) / _s + _p;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p) => _c.Distance(Local(p)) * _f;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        var s = b.Scratch;
        var mark = s.Mark;
        int n = b.Count;
        var x = s.Rent(n);
        var y = s.Rent(n);
        var z = s.Rent(n);
        Map(b.X, x, _s.X, _p.X);
        Map(b.Y, y, _s.Y, _p.Y);
        Map(b.Z, z, _s.Z, _p.Z);
        _c.Evaluate(new SdfBatch(x, y, z, s), d);
        var D = V(d);
        var f = new Vector<float>(_f);
        for (int i = 0; i < D.Length; i++)
            D[i] *= f;
        s.Release(mark);

        static void Map(ReadOnlySpan<float> src, Span<float> dst, float sc, float pv)
        {
            var S = V(src);
            var Dd = V(dst);
            var vs = new Vector<float>(sc);
            var vp = new Vector<float>(pv);
            for (int i = 0; i < Dd.Length; i++)
                Dd[i] = (S[i] - vp) / vs + vp;
        }
    }
    private SdfBox LocalBox(in SdfBox box)
    {
        var a = Local(box.Min);
        var c = Local(box.Max);
        return new SdfBox(Vector3.Min(a, c), Vector3.Max(a, c));
    }
    public override SdfRange Range(in SdfBox box)
    {
        var r = _c.Range(LocalBox(box));
        return Scale(r);
    }
    private SdfRange Scale(SdfRange r) => _f >= 0 ? new SdfRange(r.Lo * _f, r.Hi * _f) : new SdfRange(r.Hi * _f, r.Lo * _f);
    public override Sdf Prune(in SdfBox box, out SdfRange range)
    {
        var c = _c.Prune(LocalBox(box), out var r);
        range = Scale(r);
        return ReferenceEquals(c, _c) ? this : new StretchSdf(c, _s, _p, _f);
    }
}

/// <summary>f(p) − g(p) with |g| ≤ amount.</summary>
internal sealed class DisplaceSdf : Sdf
{
    private readonly Sdf _c; private readonly float _amt; private readonly SdfPointFn _f; private readonly SdfBatchFn? _bf;
    public DisplaceSdf(Sdf c, float amt, SdfPointFn f, SdfBatchFn? bf)
    {
        _c = c;
        _amt = amt;
        _f = f;
        _bf = bf;
    }
    public override int NodeCount => 1 + _c.NodeCount;
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p) => _c.Distance(p) - _f(p);
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        _c.Evaluate(b, d);
        if (_bf != null)
        {
            var s = b.Scratch;
            var mark = s.Mark;
            var g = s.Rent(b.Count);
            _bf(b.X, b.Y, b.Z, g);
            var D = V(d);
            var G = V((Span<float>)g);
            for (int i = 0; i < D.Length; i++)
                D[i] -= G[i];
            s.Release(mark);
            return;
        }
        for (int i = 0; i < d.Length; i++)
            d[i] -= _f(new Vector3(b.X[i], b.Y[i], b.Z[i]));
    }
    public override SdfRange Range(in SdfBox box)
    {
        var r = _c.Range(box);
        return new SdfRange(r.Lo - _amt, r.Hi + _amt);
    }
    public override Sdf Prune(in SdfBox box, out SdfRange range)
    {
        var c = _c.Prune(box, out var r);
        range = new SdfRange(r.Lo - _amt, r.Hi + _amt);
        return ReferenceEquals(c, _c) ? this : new DisplaceSdf(c, _amt, _f, _bf);
    }
}

internal sealed class FieldSdf : Sdf
{
    private readonly SdfPointFn _f; private readonly SdfBatchFn? _bf; private readonly float _l;
    public FieldSdf(SdfPointFn f, SdfBatchFn? bf, float lipschitz)
    {
        _f = f;
        _bf = bf;
        _l = lipschitz;
    }
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override float Distance(Vector3 p) => _f(p);
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code: never tier-0
    public override void Evaluate(in SdfBatch b, Span<float> d)
    {
        if (_bf != null)
        {
            _bf(b.X, b.Y, b.Z, d);
            return;
        }
        for (int i = 0; i < d.Length; i++)
            d[i] = _f(new Vector3(b.X[i], b.Y[i], b.Z[i]));
    }
    public override SdfRange Range(in SdfBox box)
    {
        float v = _f(box.Center), r = box.Radius * _l;
        float e = 1e-6f * (1 + MathF.Abs(v) + r);
        return new SdfRange(v - r - e, v + r + e);
    }
}

// [malleus-physics] 3D rigid-body dynamics: small math helpers (3×3 matrices, quaternion integration, softness).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine.Dynamics;

/// <summary>A 3×3 matrix stored by columns (inertia tensors, effective masses). Allocation-free value type.</summary>
public struct Mat3
{
    public Vector3 C0, C1, C2;
    public Mat3(Vector3 c0, Vector3 c1, Vector3 c2)
    {
        C0 = c0;
        C1 = c1;
        C2 = c2;
    }
    public static Mat3 Identity => new(Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
    public static Mat3 Zero => default;
    public static Mat3 Diagonal(Vector3 d) => new(new Vector3(d.X, 0, 0), new Vector3(0, d.Y, 0), new Vector3(0, 0, d.Z));
    public static Mat3 Diagonal(float d) => Diagonal(new Vector3(d));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Vector3 Mul(Vector3 v) => C0 * v.X + C1 * v.Y + C2 * v.Z;
    public static Vector3 operator *(in Mat3 m, Vector3 v) => m.C0 * v.X + m.C1 * v.Y + m.C2 * v.Z;
    public static Mat3 operator *(in Mat3 a, in Mat3 b) => new(a.Mul(b.C0), a.Mul(b.C1), a.Mul(b.C2));
    public static Mat3 operator +(in Mat3 a, in Mat3 b) => new(a.C0 + b.C0, a.C1 + b.C1, a.C2 + b.C2);
    public static Mat3 operator -(in Mat3 a, in Mat3 b) => new(a.C0 - b.C0, a.C1 - b.C1, a.C2 - b.C2);
    public static Mat3 operator *(in Mat3 a, float k) => new(a.C0 * k, a.C1 * k, a.C2 * k);

    public readonly Mat3 Transpose() => new(new Vector3(C0.X, C1.X, C2.X), new Vector3(C0.Y, C1.Y, C2.Y), new Vector3(C0.Z, C1.Z, C2.Z));

    /// <summary>Rotation matrix of a unit quaternion.</summary>
    public static Mat3 FromQuaternion(Quaternion q)
    {
        float x = q.X, y = q.Y, z = q.Z, w = q.W;
        float xx = x * x, yy = y * y, zz = z * z, xy = x * y, xz = x * z, yz = y * z, wx = w * x, wy = w * y, wz = w * z;
        return new Mat3(
            new Vector3(1 - 2 * (yy + zz), 2 * (xy + wz), 2 * (xz - wy)),
            new Vector3(2 * (xy - wz), 1 - 2 * (xx + zz), 2 * (yz + wx)),
            new Vector3(2 * (xz + wy), 2 * (yz - wx), 1 - 2 * (xx + yy)));
    }

    /// <summary>R · D · Rᵀ for a symmetric local tensor D (inverse inertia into world space).</summary>
    public static Mat3 Rotate(in Mat3 r, in Mat3 local) => r * local * r.Transpose();

    /// <summary>Skew-symmetric cross-product matrix: Skew(a) · b = a × b.</summary>
    public static Mat3 Skew(Vector3 a) => new(new Vector3(0, a.Z, -a.Y), new Vector3(-a.Z, 0, a.X), new Vector3(a.Y, -a.X, 0));

    public readonly float Determinant() => Vector3.Dot(C0, Vector3.Cross(C1, C2));

    /// <summary>Inverse (zero matrix when singular).</summary>
    public readonly Mat3 Inverse()
    {
        float det = Determinant();
        if (MathF.Abs(det) < 1e-20f)
            return default;
        float inv = 1 / det;
        // rows of the inverse = cross products of columns
        var r0 = Vector3.Cross(C1, C2) * inv;
        var r1 = Vector3.Cross(C2, C0) * inv;
        var r2 = Vector3.Cross(C0, C1) * inv;
        return new Mat3(r0, r1, r2).Transpose();
    }

    /// <summary>Solve this · x = b for a symmetric positive (semi)definite matrix (zero when singular).</summary>
    public readonly Vector3 Solve(Vector3 b)
    {
        float det = Determinant();
        if (MathF.Abs(det) < 1e-20f)
            return Vector3.Zero;
        float inv = 1 / det;
        return new Vector3(Vector3.Dot(b, Vector3.Cross(C1, C2)) * inv,
                           Vector3.Dot(C0, Vector3.Cross(b, C2)) * inv,
                           Vector3.Dot(C0, Vector3.Cross(C1, b)) * inv);
    }
}

/// <summary>Soft-constraint coefficients (Box2D v3's b2Softness): a constraint behaves as a damped spring of a given
/// frequency and damping ratio, which is what keeps the sub-stepped solver stable under big mass ratios.</summary>
public struct Softness
{
    public float BiasRate, MassScale, ImpulseScale;
    public static Softness Make(float hertz, float zeta, float h)
    {
        if (hertz <= 0)
            return new Softness { BiasRate = 0, MassScale = 1, ImpulseScale = 0 };
        float omega = 2 * MathF.PI * hertz;
        float a1 = 2 * zeta + h * omega, a2 = h * omega * a1, a3 = 1 / (1 + a2);
        return new Softness { BiasRate = omega / a1, MassScale = a2 * a3, ImpulseScale = a3 };
    }
}

internal static class QMath
{
    /// <summary>q advanced by angular velocity w over h (first-order, renormalised).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Quaternion Integrate(Quaternion q, Vector3 w, float h)
    {
        var dq = new Quaternion(w.X, w.Y, w.Z, 0) * q;
        var r = new Quaternion(q.X + 0.5f * h * dq.X, q.Y + 0.5f * h * dq.Y, q.Z + 0.5f * h * dq.Z, q.W + 0.5f * h * dq.W);
        float l = MathF.Sqrt(r.X * r.X + r.Y * r.Y + r.Z * r.Z + r.W * r.W);
        return l > 1e-12f ? new Quaternion(r.X / l, r.Y / l, r.Z / l, r.W / l) : Quaternion.Identity;
    }
    /// <summary>Rotation vector (axis × angle, shortest way) of a unit quaternion.</summary>
    public static Vector3 ToRotationVector(Quaternion q)
    {
        if (q.W < 0)
            q = new Quaternion(-q.X, -q.Y, -q.Z, -q.W);
        var v = new Vector3(q.X, q.Y, q.Z);
        float s = v.Length();
        if (s < 1e-7f)
            return v * 2;
        float angle = 2 * MathF.Atan2(s, q.W);
        return v * (angle / s);
    }
    /// <summary>Two unit vectors orthogonal to n (and to each other).</summary>
    public static void Basis(Vector3 n, out Vector3 t1, out Vector3 t2)
    {
        // Duff et al. 2017 (branchless orthonormal basis)
        float sign = n.Z >= 0 ? 1f : -1f;
        float a = -1 / (sign + n.Z), b = n.X * n.Y * a;
        t1 = new Vector3(1 + sign * n.X * n.X * a, sign * b, -sign * n.X);
        t2 = new Vector3(b, sign + n.Y * n.Y * a, -n.Y);
    }
    public static float Wrap(float a)
    {
        while (a > MathF.PI)
            a -= 2 * MathF.PI;
        while (a < -MathF.PI)
            a += 2 * MathF.PI;
        return a;
    }
}

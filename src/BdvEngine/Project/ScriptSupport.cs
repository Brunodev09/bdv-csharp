using System.Numerics;

namespace BdvEngine;

/// <summary>
/// Vector / quaternion / matrix operations as methods — what TypeScript scripts use instead of C#'s operators
/// (TS has no operator overloading): <c>a.Add(b)</c>, <c>v.Mul(speed * dt)</c>, <c>dir.Normalized()</c>,
/// <c>p.WithY(0)</c>. They work from C# too (extension methods). All of them return a new value; vectors are values
/// (copies), like Godot's.
/// </summary>
public static class VectorOps
{
    // ── Vector2 ────────────────────────────────────────────────────────────────────────────────
    public static Vector2 Add(this Vector2 a, Vector2 b) => a + b;
    public static Vector2 Sub(this Vector2 a, Vector2 b) => a - b;
    public static Vector2 Mul(this Vector2 a, float s) => a * s;
    public static Vector2 Mul(this Vector2 a, Vector2 b) => a * b;
    public static Vector2 Div(this Vector2 a, float s) => a / s;
    public static Vector2 Div(this Vector2 a, Vector2 b) => a / b;
    public static Vector2 Neg(this Vector2 a) => -a;
    public static float Dot(this Vector2 a, Vector2 b) => Vector2.Dot(a, b);
    /// <summary>Unit length, or zero for a zero vector (never NaN).</summary>
    public static Vector2 Normalized(this Vector2 a)
    {
        var l = a.Length();
        return l > 1e-12f ? a / l : Vector2.Zero;
    }
    public static float DistanceTo(this Vector2 a, Vector2 b) => Vector2.Distance(a, b);
    public static float DistanceSquaredTo(this Vector2 a, Vector2 b) => Vector2.DistanceSquared(a, b);
    public static Vector2 Lerp(this Vector2 a, Vector2 b, float t) => Vector2.Lerp(a, b, t);
    /// <summary>Move towards <paramref name="to"/> by at most <paramref name="delta"/> (Godot's move_toward).</summary>
    public static Vector2 MoveToward(this Vector2 a, Vector2 to, float delta)
    {
        var d = to - a;
        var l = d.Length();
        return l <= delta || l < 1e-12f ? to : a + d / l * delta;
    }
    public static Vector2 LimitLength(this Vector2 a, float max)
    {
        var l = a.Length();
        return l > max && l > 1e-12f ? a * (max / l) : a;
    }
    public static Vector2 WithX(this Vector2 a, float x) => new(x, a.Y);
    public static Vector2 WithY(this Vector2 a, float y) => new(a.X, y);
    public static Vector2 Abs(this Vector2 a) => Vector2.Abs(a);
    public static Vector2 Min(this Vector2 a, Vector2 b) => Vector2.Min(a, b);
    public static Vector2 Max(this Vector2 a, Vector2 b) => Vector2.Max(a, b);
    public static Vector2 Clamp(this Vector2 a, Vector2 min, Vector2 max) => Vector2.Clamp(a, min, max);
    /// <summary>The angle of the vector in radians (atan2(y, x)).</summary>
    public static float Angle(this Vector2 a) => MathF.Atan2(a.Y, a.X);
    public static Vector2 Rotated(this Vector2 a, float radians)
    {
        float c = MathF.Cos(radians), s = MathF.Sin(radians);
        return new(a.X * c - a.Y * s, a.X * s + a.Y * c);
    }
    public static bool ApproxEquals(this Vector2 a, Vector2 b, float epsilon = 1e-5f) => MathF.Abs(a.X - b.X) <= epsilon && MathF.Abs(a.Y - b.Y) <= epsilon;
    /// <summary>(x, 0, y): a 2D direction on the ground plane.</summary>
    public static Vector3 ToXZ(this Vector2 a, float y = 0) => new(a.X, y, a.Y);

    // ── Vector3 ────────────────────────────────────────────────────────────────────────────────
    public static Vector3 Add(this Vector3 a, Vector3 b) => a + b;
    public static Vector3 Sub(this Vector3 a, Vector3 b) => a - b;
    public static Vector3 Mul(this Vector3 a, float s) => a * s;
    public static Vector3 Mul(this Vector3 a, Vector3 b) => a * b;
    public static Vector3 Div(this Vector3 a, float s) => a / s;
    public static Vector3 Div(this Vector3 a, Vector3 b) => a / b;
    public static Vector3 Neg(this Vector3 a) => -a;
    public static float Dot(this Vector3 a, Vector3 b) => Vector3.Dot(a, b);
    public static Vector3 Cross(this Vector3 a, Vector3 b) => Vector3.Cross(a, b);
    /// <summary>Unit length, or zero for a zero vector (never NaN).</summary>
    public static Vector3 Normalized(this Vector3 a)
    {
        var l = a.Length();
        return l > 1e-12f ? a / l : Vector3.Zero;
    }
    public static float DistanceTo(this Vector3 a, Vector3 b) => Vector3.Distance(a, b);
    public static float DistanceSquaredTo(this Vector3 a, Vector3 b) => Vector3.DistanceSquared(a, b);
    public static Vector3 Lerp(this Vector3 a, Vector3 b, float t) => Vector3.Lerp(a, b, t);
    /// <summary>Move towards <paramref name="to"/> by at most <paramref name="delta"/> (Godot's move_toward).</summary>
    public static Vector3 MoveToward(this Vector3 a, Vector3 to, float delta)
    {
        var d = to - a;
        var l = d.Length();
        return l <= delta || l < 1e-12f ? to : a + d / l * delta;
    }
    public static Vector3 LimitLength(this Vector3 a, float max)
    {
        var l = a.Length();
        return l > max && l > 1e-12f ? a * (max / l) : a;
    }
    public static Vector3 WithX(this Vector3 a, float x) => new(x, a.Y, a.Z);
    public static Vector3 WithY(this Vector3 a, float y) => new(a.X, y, a.Z);
    public static Vector3 WithZ(this Vector3 a, float z) => new(a.X, a.Y, z);
    public static Vector3 Abs(this Vector3 a) => Vector3.Abs(a);
    public static Vector3 Min(this Vector3 a, Vector3 b) => Vector3.Min(a, b);
    public static Vector3 Max(this Vector3 a, Vector3 b) => Vector3.Max(a, b);
    public static Vector3 Clamp(this Vector3 a, Vector3 min, Vector3 max) => Vector3.Clamp(a, min, max);
    /// <summary>Rotated by a quaternion.</summary>
    public static Vector3 Rotated(this Vector3 a, Quaternion q) => Vector3.Transform(a, q);
    /// <summary>Rotated around a (unit) axis by an angle in radians.</summary>
    public static Vector3 Rotated(this Vector3 a, Vector3 axis, float radians) => Vector3.Transform(a, Quaternion.CreateFromAxisAngle(axis, radians));
    /// <summary>The angle between two vectors in radians (0..π).</summary>
    public static float AngleTo(this Vector3 a, Vector3 b)
    {
        var d = MathF.Sqrt(a.LengthSquared() * b.LengthSquared());
        return d < 1e-12f ? 0 : MathF.Acos(Math.Clamp(Vector3.Dot(a, b) / d, -1f, 1f));
    }
    public static bool ApproxEquals(this Vector3 a, Vector3 b, float epsilon = 1e-5f) => MathF.Abs(a.X - b.X) <= epsilon && MathF.Abs(a.Y - b.Y) <= epsilon && MathF.Abs(a.Z - b.Z) <= epsilon;
    /// <summary>(x, z): the ground-plane part.</summary>
    public static Vector2 XZ(this Vector3 a) => new(a.X, a.Z);
    /// <summary>(x, y).</summary>
    public static Vector2 XY(this Vector3 a) => new(a.X, a.Y);

    // ── Vector4 ────────────────────────────────────────────────────────────────────────────────
    public static Vector4 Add(this Vector4 a, Vector4 b) => a + b;
    public static Vector4 Sub(this Vector4 a, Vector4 b) => a - b;
    public static Vector4 Mul(this Vector4 a, float s) => a * s;
    public static Vector4 Mul(this Vector4 a, Vector4 b) => a * b;
    public static Vector4 Div(this Vector4 a, float s) => a / s;
    public static Vector4 Neg(this Vector4 a) => -a;
    public static float Dot(this Vector4 a, Vector4 b) => Vector4.Dot(a, b);
    public static Vector4 Lerp(this Vector4 a, Vector4 b, float t) => Vector4.Lerp(a, b, t);

    // ── Quaternion / Matrix4x4 ─────────────────────────────────────────────────────────────────
    /// <summary>a then b combined (a * b).</summary>
    public static Quaternion Mul(this Quaternion a, Quaternion b) => a * b;
    /// <summary>Rotate a vector by this quaternion.</summary>
    public static Vector3 Rotate(this Quaternion q, Vector3 v) => Vector3.Transform(v, q);
    public static Quaternion Inverse(this Quaternion q) => Quaternion.Inverse(q);
    public static Quaternion Normalized(this Quaternion q) => Quaternion.Normalize(q);
    public static Quaternion Slerp(this Quaternion a, Quaternion b, float t) => Quaternion.Slerp(a, b, t);
    public static Matrix4x4 Mul(this Matrix4x4 a, Matrix4x4 b) => a * b;
    public static Vector3 TransformPoint(this Matrix4x4 m, Vector3 p) => Vector3.Transform(p, m);
    public static Vector3 TransformDirection(this Matrix4x4 m, Vector3 d) => Vector3.TransformNormal(d, m);
    /// <summary>The inverse, or the identity when the matrix is not invertible.</summary>
    public static Matrix4x4 Inverted(this Matrix4x4 m) => Matrix4x4.Invert(m, out var inv) ? inv : Matrix4x4.Identity;
}

/// <summary>
/// A box for a C# <c>out</c> / <c>ref</c> parameter, for TypeScript scripts (TS has no out parameters):
/// <code>
/// const hit = new Out&lt;float&gt;();
/// if (anim.Clip.TryGetMarker("step", hit)) step(hit.Value);
/// </code>
/// tsnet passes <c>out hit.Value</c>. C# code can use it too.
/// </summary>
public sealed class Out<T>
{
    public T Value = default!;
    public Out()
    {
    }
    public Out(T value)
    {
        Value = value;
    }
    public override string ToString() => $"Out({Value})";
}

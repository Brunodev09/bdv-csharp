using System.Numerics;

namespace BdvEngine.Editor;

/// <summary>
/// Euler conversions the inspector and gizmos need.
/// <para>The engine's <see cref="Transform.Rotation"/> builds <c>RotX·RotY·RotZ</c> in System.Numerics' row-vector
/// convention, which is three.js order <b>'ZYX'</b> (column-vector <c>Rz·Ry·Rx</c>). Games ported from three.js set
/// orientation through quaternions from three's default order <b>'XYZ'</b> (<c>Three.Euler</c> / <c>SetEuler</c>), so a
/// quaternion transform is shown and edited as three.js XYZ Euler.</para>
/// </summary>
public static class EulerMath
{
    public const float Rad2Deg = 180f / MathF.PI, Deg2Rad = MathF.PI / 180f;

    /// <summary>three.js <c>Quaternion.setFromEuler</c>, order 'XYZ'.</summary>
    public static Quaternion QuaternionFromThreeXyz(Vector3 e)
    {
        float c1 = MathF.Cos(e.X / 2), c2 = MathF.Cos(e.Y / 2), c3 = MathF.Cos(e.Z / 2);
        float s1 = MathF.Sin(e.X / 2), s2 = MathF.Sin(e.Y / 2), s3 = MathF.Sin(e.Z / 2);
        return new Quaternion(
            s1 * c2 * c3 + c1 * s2 * s3,
            c1 * s2 * c3 - s1 * c2 * s3,
            c1 * c2 * s3 + s1 * s2 * c3,
            c1 * c2 * c3 - s1 * s2 * s3);
    }

    /// <summary>three.js <c>Euler.setFromQuaternion</c>, order 'XYZ' (radians).</summary>
    public static Vector3 ThreeXyzFromQuaternion(Quaternion q)
    {
        var m = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
        // column-vector element (row i, col j) = row-vector M.Mji
        float m11 = m.M11, m12 = m.M21, m13 = m.M31, m22 = m.M22, m23 = m.M32, m32 = m.M23, m33 = m.M33;
        float y = MathF.Asin(Math.Clamp(m13, -1f, 1f));
        float x, z;
        if (MathF.Abs(m13) < 0.9999999f)
        {
            x = MathF.Atan2(-m23, m33);
            z = MathF.Atan2(-m12, m11);
        }
        else
        {
            x = MathF.Atan2(m32, m22);
            z = 0;
        }
        return new Vector3(x, y, z);
    }

    /// <summary>Three.js XYZ Euler of a quaternion, choosing between the two equivalent solutions the one with the smaller
    /// X and Z — a pure yaw of 170° reads (0, 170, 0), not (180, 10, 180). For display and editing.</summary>
    public static Vector3 ThreeXyzNice(Quaternion q)
    {
        var e = ThreeXyzFromQuaternion(q);
        var alt = new Vector3(Wrap(e.X + MathF.PI), Wrap(MathF.PI - e.Y), Wrap(e.Z + MathF.PI));
        return MathF.Abs(alt.X) + MathF.Abs(alt.Z) + 1e-4f < MathF.Abs(e.X) + MathF.Abs(e.Z) ? alt : e;
    }

    private static float Wrap(float a)
    {
        while (a > MathF.PI)
            a -= 2 * MathF.PI;
        while (a < -MathF.PI)
            a += 2 * MathF.PI;
        return a;
    }

    /// <summary>The engine's own Euler (three 'ZYX') → quaternion — what <see cref="Transform.GetMatrix"/> builds.</summary>
    public static Quaternion QuaternionFromEngineEuler(Vector3 e)
    {
        float c1 = MathF.Cos(e.X / 2), c2 = MathF.Cos(e.Y / 2), c3 = MathF.Cos(e.Z / 2);
        float s1 = MathF.Sin(e.X / 2), s2 = MathF.Sin(e.Y / 2), s3 = MathF.Sin(e.Z / 2);
        return new Quaternion(
            s1 * c2 * c3 - c1 * s2 * s3,
            c1 * s2 * c3 + s1 * c2 * s3,
            c1 * c2 * s3 - s1 * s2 * c3,
            c1 * c2 * c3 + s1 * s2 * s3);
    }

    /// <summary>Quaternion → the engine's Euler (three 'ZYX'), so a rotate gizmo can write back to a transform that
    /// uses <see cref="Transform.Rotation"/> without switching it to the quaternion path.</summary>
    public static Vector3 EngineEulerFromQuaternion(Quaternion q)
    {
        var m = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q));
        float m11 = m.M11, m12 = m.M21, m21 = m.M12, m22 = m.M22, m31 = m.M13, m32 = m.M23, m33 = m.M33;
        float y = MathF.Asin(-Math.Clamp(m31, -1f, 1f));
        float x, z;
        if (MathF.Abs(m31) < 0.9999999f)
        {
            x = MathF.Atan2(m32, m33);
            z = MathF.Atan2(m21, m11);
        }
        else
        {
            x = 0;
            z = MathF.Atan2(-m12, m22);
        }
        return new Vector3(x, y, z);
    }

    /// <summary>The transform's local rotation as a quaternion, whichever representation it uses.</summary>
    public static Quaternion LocalRotation(Transform t) => t.UseOrientation ? t.Orientation : QuaternionFromEngineEuler(t.Rotation);

    /// <summary>Write a local rotation back in the transform's own representation.</summary>
    public static void SetLocalRotation(Transform t, Quaternion q)
    {
        q = Quaternion.Normalize(q);
        if (t.UseOrientation)
            t.Orientation = q;
        else
            t.Rotation = EngineEulerFromQuaternion(q);
    }

    public static Vector3 ToDeg(Vector3 r) => r * Rad2Deg;
    public static Vector3 ToRad(Vector3 d) => d * Deg2Rad;

    /// <summary>World-space rotation of a node (from its world matrix, scale removed).</summary>
    public static Quaternion WorldRotation(SimObject o)
    {
        return Matrix4x4.Decompose(o.WorldMatrix, out _, out var q, out _) ? q : Quaternion.Identity;
    }
}

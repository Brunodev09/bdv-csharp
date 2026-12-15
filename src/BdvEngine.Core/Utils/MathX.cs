using System.Numerics;

namespace BdvEngine;

/// <summary>
/// three.js <c>MathUtils</c> for game feel: frame-rate-independent smoothing, remapping and
/// angle helpers. <c>Damp</c> is the one to reach for — <c>x = Lerp(x, target, 0.1f)</c> every frame
/// runs faster at 144 Hz than at 60; <c>x = MathX.Damp(x, target, 10f, dt)</c> doesn't.
/// <code>
/// camPos  = MathX.Damp(camPos, desired, lambda: 8f, dt);       // smooth follow
/// yaw     = MathX.DampAngle(yaw, targetYaw, 12f, dt);          // turn the short way round
/// speed   = MathX.Approach(speed, maxSpeed, accel * dt);       // constant-rate ramp
/// float k = MathX.Remap(dist, 2f, 10f, 1f, 0f);                // clamped linear remap
/// </code>
/// </summary>
public static class MathX
{
    /// <summary>Exponential smoothing toward <paramref name="b"/>; <paramref name="lambda"/> ≈ how
    /// many times per second the gap shrinks by e (higher = snappier).</summary>
    public static float Damp(float a, float b, float lambda, float dt) => b + (a - b) * MathF.Exp(-lambda * dt);
    public static Vector2 Damp(Vector2 a, Vector2 b, float lambda, float dt) => b + (a - b) * MathF.Exp(-lambda * dt);
    public static Vector3 Damp(Vector3 a, Vector3 b, float lambda, float dt) => b + (a - b) * MathF.Exp(-lambda * dt);
    public static Quaternion Damp(Quaternion a, Quaternion b, float lambda, float dt)
        => Quaternion.Slerp(a, b, 1f - MathF.Exp(-lambda * dt));

    /// <summary><see cref="Damp(float,float,float,float)"/> for angles in radians, taking the short way.</summary>
    public static float DampAngle(float a, float b, float lambda, float dt) => a + DeltaAngle(a, b) * (1f - MathF.Exp(-lambda * dt));

    /// <summary>Signed shortest difference b - a in radians, in (-π, π].</summary>
    public static float DeltaAngle(float a, float b)
    {
        float d = (b - a) % MathF.Tau;
        if (d > MathF.PI)
            d -= MathF.Tau;
        else if (d <= -MathF.PI)
            d += MathF.Tau;
        return d;
    }

    /// <summary>Move toward <paramref name="target"/> by at most <paramref name="maxStep"/> (Unity's MoveTowards).</summary>
    public static float Approach(float value, float target, float maxStep)
        => value < target ? MathF.Min(value + maxStep, target) : MathF.Max(value - maxStep, target);
    public static Vector3 Approach(Vector3 value, Vector3 target, float maxStep)
    {
        var d = target - value;
        float len = d.Length();
        return len <= maxStep || len < 1e-6f ? target : value + d / len * maxStep;
    }

    public static float Lerp(float a, float b, float t) => a + (b - a) * t;
    public static float InverseLerp(float a, float b, float v) => MathF.Abs(b - a) < 1e-9f ? 0f : (v - a) / (b - a);
    /// <summary>Map <paramref name="v"/> from [inMin, inMax] to [outMin, outMax], clamped.</summary>
    public static float Remap(float v, float inMin, float inMax, float outMin, float outMax)
        => Lerp(outMin, outMax, Clamp01(InverseLerp(inMin, inMax, v)));
    public static float Clamp01(float v) => Math.Clamp(v, 0f, 1f);
    public static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Clamp01((x - edge0) / (edge1 - edge0));
        return t * t * (3f - 2f * t);
    }
    /// <summary>Repeats <paramref name="t"/> in [0, length) — also for negatives.</summary>
    public static float Wrap(float t, float length)
    {
        float r = t % length;
        return r < 0 ? r + length : r;
    }

    public static float Deg(float radians) => radians * (180f / MathF.PI);
    public static float Rad(float degrees) => degrees * (MathF.PI / 180f);

    /// <summary>Yaw (radians, 0 = -Z, positive = turn left) that faces along <paramref name="dir"/> on
    /// the ground plane — the convention used by <see cref="PointerLockControls"/>.</summary>
    public static float YawOf(Vector3 dir) => MathF.Atan2(-dir.X, -dir.Z);
}

// [wyrdmark-ocean] Buoyancy from the real wave surface, for any physics backend (forces out, nothing applied).
using System.Numerics;

namespace BdvEngine;

/// <summary>[wyrdmark-ocean] Settings of <see cref="OceanBuoyancy.Compute"/> (WYRDMARK's <c>ocean.buoyancy</c> options).</summary>
public struct BuoyancySettings
{
    /// <summary>Displaced volume (m³) with every point fully under; spread equally over the points.</summary>
    public float Volume;
    /// <summary>Submersion (m) at which a point gives its full share of lift.</summary>
    public float FullDepth;
    /// <summary>Vertical damping (1/s) relative to the water's vertical motion.</summary>
    public float Damping;
    /// <summary>Horizontal drag (1/s) relative to the water's flow (orbital motion).</summary>
    public float Drag;
    /// <summary>Extra drag (1/s) across the body's local X axis (a keel).</summary>
    public float Lateral;
    /// <summary>Water density (kg/m³).</summary>
    public float Density;
    /// <summary>Added mass (fraction of the displaced water's mass): water around a heaving hull must be accelerated with it, so
    /// the vertical forces act on mass + AddedMass·ρ·V_submerged — a hull no longer leaps off steep storm crests. 0 = WYRDMARK's
    /// model (none). Assumes the caller applies gravity (−9.81·mass) itself, as without it.</summary>
    public float AddedMass;
    /// <summary>Lift along the surface normal (true: a hull on a wave face is pushed down-slope, it surfs) or straight up.</summary>
    public bool AlongNormal;
    public static BuoyancySettings Default(float volume, float fullDepth = 0.5f) =>
        new()
        {
            Volume = volume,
            FullDepth = fullDepth,
            Damping = 2.5f,
            Drag = 0.4f,
            Lateral = 0f,
            Density = 1000f,
            AlongNormal = false
        };
}

/// <summary>
/// [wyrdmark-ocean] Archimedes per hull point from the ocean's CPU queries + damping and drag relative to the MOVING water
/// (the waves' orbital velocity), returned as a force and a torque about the body's centre of mass — apply them with
/// whatever physics the game uses (BdvEngine.Dynamics, Jolt, a hand integrator). Thread-safe (it only queries
/// <see cref="OceanWaves"/>); allocation-free with caller buffers; one snapshot for all points.
/// <code>
/// var sub = OceanBuoyancy.Compute(waves, pos, rot, linVel, angVel, mass, hullPoints, settings, scratch, out var f, out var t);
/// body.AddForce(f); body.AddTorque(t);
/// </code>
/// </summary>
public static class OceanBuoyancy
{
    /// <summary>Scratch for <see cref="Compute"/> (reuse one per body or per thread).</summary>
    public sealed class Scratch
    {
        public Vector3[] World = Array.Empty<Vector3>();
        public Vector2[] Xz = Array.Empty<Vector2>();
        public OceanSample[] Samples = Array.Empty<OceanSample>();
        public void Ensure(int n)
        {
            if (World.Length >= n)
                return;
            World = new Vector3[n];
            Xz = new Vector2[n];
            Samples = new OceanSample[n];
        }
    }

    /// <summary>Forces of the water on a rigid body. <paramref name="localPoints"/> are body-local (hull bottom / bilges / keel).
    /// Returns the submerged fraction 0…1 (0 = out of the water). Gravity is NOT included.</summary>
    public static float Compute(OceanWaves waves, Vector3 position, Quaternion rotation, Vector3 linearVelocity, Vector3 angularVelocity,
        float mass, ReadOnlySpan<Vector3> localPoints, in BuoyancySettings s, Scratch scratch, out Vector3 force, out Vector3 torque, double? time = null)
    {
        force = default;
        torque = default;
        int n = localPoints.Length;
        if (n == 0)
            return 0;
        scratch.Ensure(n);
        var wp = scratch.World;
        var xz = scratch.Xz;
        var smp = scratch.Samples;
        for (int i = 0; i < n; i++)
        {
            wp[i] = position + Vector3.Transform(localPoints[i], rotation);
            xz[i] = new Vector2(wp[i].X, wp[i].Z);
        }
        waves.SampleMany(xz.AsSpan(0, n), smp.AsSpan(0, n), time);
        var keel = Vector3.Transform(Vector3.UnitX, rotation);
        float mp = mass / n, lift = s.Density * 9.81f * s.Volume / n, full = MathF.Max(1e-3f, s.FullDepth), sub = 0;
        for (int i = 0; i < n; i++)
        {
            float d = smp[i].Height - wp[i].Y;
            if (d <= 0)
                continue;
            float f = MathF.Min(1f, d / full);
            sub += f;
            var r = wp[i] - position;
            var rel = linearVelocity + Vector3.Cross(angularVelocity, r) - smp[i].Velocity;
            var up = s.AlongNormal ? smp[i].Normal : Vector3.UnitY;
            var fi = up * (lift * f) - new Vector3(rel.X * s.Drag, rel.Y * s.Damping, rel.Z * s.Drag) * (mp * f);
            if (s.Lateral > 0)
                fi -= keel * (Vector3.Dot(rel, keel) * s.Lateral * mp * f);
            force += fi;
            torque += Vector3.Cross(r, fi);
        }
        if (s.AddedMass > 0 && sub > 0)
        {
            // the water carried along shares the hull's heave and its roll / pitch: scale those responses by m / (m + m_added)
            // (yaw and the horizontal forces are left alone)
            // (m + m_a)·a = F − m·g: scale the NET vertical force; the caller adds −m·g as before, so return k·(F − m·g) + m·g
            float k = mass / (mass + s.AddedMass * s.Density * s.Volume * (sub / n));
            float g = 9.81f * mass;
            force.Y = k * (force.Y - g) + g;
            torque.X *= k;
            torque.Z *= k;
        }
        return sub / n;
    }
}

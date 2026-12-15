// [wyrdmark-ocean] The ocean as a Physics3D water surface: buoyancy (the hull-shape model, probes, volumes) and swimming
// query the same CPU waves the GPU draws.
using System.Numerics;
using BdvEngine.Physics3D;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-ocean] <see cref="IWaterSurface"/> over <see cref="OceanWaves"/>: height, normal, orbital velocity and the
/// water's vertical acceleration (Froude–Krylov lift in <see cref="BuoyancyDesc.HullShape"/>). Thread-safe, allocation-free;
/// <see cref="SampleMany"/> answers a whole physics step's points from one snapshot.
/// <code>
/// world.Water = new OceanWater(ocean.Waves) { ClockOffset = ocean.Clock - world.Time };   // keep the clocks together
/// var hull = OpenHull.FromMesh(karvePositions, new OpenHullOptions { DeckY = 0.5f, MaxHullY = 2.6f, Mass = 1800, Draft = 0.42f });
/// var ship = world.CreateBody(RigidBodyDesc.Dynamic(hull.Shape, at, mass: 1800) with { AllowSleep = false });
/// world.SetBuoyancy(ship, hull.ShapeBuoyancy());
/// </code>
/// </summary>
public sealed class OceanWater : IWaterSurface
{
    public readonly OceanWaves Waves;
    /// <summary>Wave time = physics time + this (set it when the two clocks have different origins; e.g. once per frame
    /// <c>ocean.Clock − world.Time</c>). Queries are answered at that wave time (the snapshot extrapolated a few frames).</summary>
    public double ClockOffset;
    /// <summary>Answer at the ocean's own clock (<see cref="OceanWaves.Time"/>) whatever time the physics asks (a world whose
    /// substeps run ahead of the frame's wave clock by less than a frame).</summary>
    public bool UseOceanClock;
    [ThreadStatic] private static OceanSample[]? _scratch;

    public OceanWater(OceanWaves waves)
    {
        Waves = waves;
    }

    /// <summary>Breaking-crest foam from the surface's Jacobian (the folding the whitecaps come from): 0 above 0.4, 1 when folded.</summary>
    private static float Aeration(float jacobian)
    {
        float t = Math.Clamp((0.4f - jacobian) / 0.5f, 0f, 1f);
        return t * t * (3 - 2 * t);
    }

    private double TimeFor(double t) => UseOceanClock ? Waves.Time : t + ClockOffset;

    public bool Sample(Vector3 p, double time, out WaterSample s)
    {
        Waves.Sample(p.X, p.Z, TimeFor(time), out var o);
        s = new WaterSample { Height = o.Height, Normal = o.Normal, Velocity = o.Velocity, Acceleration = new Vector3(0, o.VerticalAcceleration, 0), Aeration = Aeration(o.Jacobian) };
        return true;
    }

    public void SampleMany(ReadOnlySpan<Vector3> points, double time, Span<WaterSample> samples)
    {
        var sc = _scratch;
        if (sc == null || sc.Length < points.Length)
            _scratch = sc = new OceanSample[Math.Max(64, points.Length * 2)];
        Waves.SampleMany(points, sc.AsSpan(0, points.Length), TimeFor(time));
        for (int i = 0; i < points.Length; i++)
        {
            ref var o = ref sc[i];
            samples[i] = new WaterSample { Height = o.Height, Normal = o.Normal, Velocity = o.Velocity, Acceleration = new Vector3(0, o.VerticalAcceleration, 0), Aeration = Aeration(o.Jacobian) };
        }
    }
}

// [wyrdmark-physics] Buoyancy driven by a water surface the game (the ocean package's CPU wave query, a lake, a river) answers.
// Two models: Jolt's exact submerged volume of the body's shape under the local water plane (floating logs, barrels,
// corpses, debris), and probe points (WYRDMARK's hull model: per-point Archimedes lift + damping and drag relative to the moving
// water, a keel's lateral drag — a long ship pitches over crests). All buoyant bodies' points are sampled in ONE batch call.
using System.Numerics;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

/// <summary>The water at a point: surface height, normal and the water's own velocity (orbital motion, currents).
/// <see cref="Height"/> = NaN: no water there.</summary>
public struct WaterSample
{
    public float Height;
    public Vector3 Normal;
    public Vector3 Velocity;
    /// <summary>[wyrdmark-ocean] The water's own acceleration there (orbital motion; m/s²; 0 = still water). The hull-shape
    /// model's lift is ρ·V·(g + its y) — Froude–Krylov — so a floating hull follows the water instead of being flung off crests.</summary>
    public Vector3 Acceleration;
    /// <summary>[wyrdmark-ocean] 0…1: how much of the water there is breaking-crest foam (aerated water is lighter: the hull-shape
    /// model's lift falls to <see cref="BuoyancyDesc.AeratedDensity"/> of it). 0 = solid water.</summary>
    public float Aeration;
    public readonly bool Wet => !float.IsNaN(Height);
    public static WaterSample Dry => new() { Height = float.NaN, Normal = Vector3.UnitY };
}

/// <summary>A water surface the physics can ask (buoyancy, swimming). Must be thread-safe (characters update on job workers).
/// Implement <see cref="SampleMany"/> when you can evaluate many points at once faster (SIMD over a wave spectrum).</summary>
public interface IWaterSurface
{
    /// <summary>The water above / below <paramref name="point"/> at simulation time <paramref name="time"/> (s). False = dry here.</summary>
    bool Sample(Vector3 point, double time, out WaterSample sample);
    /// <summary>Many points at once (dry ones: Height = NaN). Default: <see cref="Sample"/> each.</summary>
    void SampleMany(ReadOnlySpan<Vector3> points, double time, Span<WaterSample> samples)
    {
        for (int i = 0; i < points.Length; i++)
        if (!Sample(points[i], time, out samples[i]))
            samples[i] = WaterSample.Dry;
    }
}

/// <summary>Still water at one level everywhere (a test sea, a flooded cave).</summary>
public sealed class FlatWater(float level = 0) : IWaterSurface
{
    public float Level = level;
    public Vector3 Current;
    public bool Sample(Vector3 point, double time, out WaterSample s)
    {
        s = new WaterSample { Height = Level, Normal = Vector3.UnitY, Velocity = Current };
        return true;
    }
}

/// <summary>A body's buoyancy (<see cref="PhysicsWorld3D.SetBuoyancy"/>).</summary>
public struct BuoyancyDesc
{
    /// <summary>Body-local probe points (hull corners at the waterline and along the keel). Null → the exact submerged-volume
    /// model of the body's shape under the local water plane.</summary>
    public Vector3[]? Points;
    /// <summary>Points model: displaced volume (m³) with every point fully submerged (shared equally among the points).</summary>
    public float Volume;
    /// <summary>Points model: depth (m) at which a point gives its full share.</summary>
    public float FullDepth;
    /// <summary>Points model: vertical damping (1/s) relative to the water, horizontal drag (1/s), keel drag across local X (1/s).</summary>
    public float Damping, Drag, Lateral;
    /// <summary>Volume model: a multiplier on the physical lift (1 = water of <see cref="Density"/> against the body's own density
    /// — mass / shape volume; a body lighter than water floats, heavier sinks), linear / angular drag.</summary>
    public float Buoyancy, LinearDrag, AngularDrag;
    /// <summary>Water density (kg/m³) for the points model.</summary>
    public float Density;
    /// <summary>[wyrdmark-ocean] Hull-shape model: the hull's cross-sections (strip theory: <see cref="HullSections"/>) — lift
    /// from the volume each section has below the local water surface, at its centroid (the real hull's righting moments), the
    /// water's own acceleration (Froude–Krylov), the sections' added mass and radiation damping. Null = another model.</summary>
    public HullSections? Sections;
    /// <summary>Hull-shape model: added-mass coefficient on the 2D free-surface value ρπb²/2 per metre (b = half the waterline
    /// beam; 1 = a flat section's high-frequency limit) and the heave / pitch damping ratio of each section (radiation damping).</summary>
    public float AddedMass, DampingRatio;
    /// <summary>Hull-shape model: the steepest water line across a section it feels (tan of the slope; default tan 30°: the
    /// Stokes limit — steeper is a breaking, aerated crest).</summary>
    public float MaxWaterSlope;
    /// <summary>Hull-shape model: the largest vertical acceleration of the water it feels, in g (default 0.5: gravity waves
    /// cannot hold more — the highest Stokes wave's crest falls at g/2, steeper water breaks; a spectral sum's short ripples and
    /// folded crests read far more at single points).</summary>
    public float MaxWaterAcceleration;
    /// <summary>Hull-shape model: cross-flow drag coefficient of the sections' bottoms (quadratic heave / pitch / roll damping).</summary>
    public float CrossFlowDrag;
    /// <summary>Hull-shape model: roll damping ratio of the bilges and keel (eddies; ~0.1–0.3 for a beamy keeled hull).</summary>
    public float RollDamping;
    /// <summary>Hull-shape model: the density of fully aerated water (a breaking crest's foam) relative to solid water.</summary>
    public float AeratedDensity;
    /// <summary>Hull-shape model: the pressure's horizontal push along the sloping surface (Froude–Krylov's horizontal part:
    /// down the wave's face). On by default.</summary>
    public bool HorizontalFroudeKrylov;
    /// <summary>Hull-shape model: the share of <see cref="HorizontalFroudeKrylov"/>'s push along the hull (surge: surf-riding down
    /// a following sea's faces). Default 0.5: that part comes from the surface normal at single points, which carries the short
    /// chop's slopes a long hull averages out (the karve over six storm stretches: in the water 17/18 runs at 0.5, 16/18 at 1,
    /// 13/18 across the hull only — tools/check_ocean.cs seakeep, OCEAN_SK_CONFIGS).</summary>
    public float SurgeFroudeKrylov;
    /// <summary>A multiplier on the lift (a ship taking water: 1 → 0.1 while it sinks). Live: <see cref="PhysicsWorld3D.SetBuoyancyScale"/>.</summary>
    public float Scale;

    public static BuoyancyDesc Volumetric(float buoyancy = 1f, float linearDrag = 0.5f, float angularDrag = 0.05f)
        => new()
        {
            Buoyancy = buoyancy,
            LinearDrag = linearDrag,
            AngularDrag = angularDrag,
            Density = 1000,
            Scale = 1
        };
    /// <summary>[wyrdmark-ocean] The hull-shape model from <see cref="OpenHull"/> sections. <paramref name="drag"/> /
    /// <paramref name="lateral"/>: horizontal / keel (across local X) drag rates (1/s) relative to the moving water, on the
    /// displaced water's mass (ship.ts's drag 0.06 on its probe shares ≈ 0.015 here: its probes are ~¼ submerged at rest).
    /// Defaults: the karve tuned on the engine ocean (tools/check_ocean.cs "seakeep": in the water through an S 0.85 storm at
    /// every heading, beam seas included, no capsize in the S 1.05 sea storm, ship.ts's speed in calm and moderate seas); the
    /// damping ratios sit where wide, shallow sections and a keel put them (heave 0.3, roll 0.3).</summary>
    public static BuoyancyDesc HullShape(HullSections sections, float drag = 0.015f, float lateral = 0f, float addedMass = 0.4f, float dampingRatio = 0.3f, float crossFlowDrag = 0.8f, float rollDamping = 0.3f)
        => new()
        {
            Sections = sections,
            Drag = drag,
            Lateral = lateral,
            AddedMass = addedMass,
            DampingRatio = dampingRatio,
            CrossFlowDrag = crossFlowDrag,
            RollDamping = rollDamping,
            AeratedDensity = 0.6f,
            HorizontalFroudeKrylov = true,
            SurgeFroudeKrylov = 0.5f,
            Density = 1000,
            Scale = 1,
            FullDepth = 0.5f,
            MaxWaterSlope = 0.577f,
            MaxWaterAcceleration = 0.5f
        };
    public static BuoyancyDesc Hull(Vector3[] points, float volume, float fullDepth = 0.5f, float damping = 2.4f, float drag = 0.06f, float lateral = 0)
        => new()
        {
            Points = points,
            Volume = volume,
            FullDepth = fullDepth,
            Damping = damping,
            Drag = drag,
            Lateral = lateral,
            Density = 1000,
            Scale = 1
        };
}

public sealed partial class PhysicsWorld3D
{
    /// <summary>The water buoyancy and swimming use (null = none).</summary>
    public IWaterSurface? Water;

    private struct Buoy
    {
        public BodyHandle Body;
        public BuoyancyDesc D;
        public int First, Count;   // into the sample arrays (points model: Count = points; volume model: 3 plane samples)
        public float Submerged;
        public float Size;
        public float Ixx, Izz;   // [wyrdmark-ocean] hull-shape model: the body's inertia about its local X (pitch) / Z (roll) axes
    }
    private Buoy[] _buoys = new Buoy[16];
    private int _buoyCount;
    private Vector3[] _bPts = new Vector3[64];
    private WaterSample[] _bSamples = new WaterSample[64];

    /// <summary>Make a body buoyant in <see cref="Water"/> (or change its buoyancy).</summary>
    public void SetBuoyancy(BodyHandle body, in BuoyancyDesc desc)
    {
        if (!IsAlive(body))
            return;
        var d = desc;
        if (d.Density <= 0)
            d.Density = 1000;
        if (d.Scale <= 0)
            d.Scale = 1;
        if (d.FullDepth <= 0)
            d.FullDepth = 0.5f;
        if (d.Sections != null && d.MaxWaterSlope <= 0)
            d.MaxWaterSlope = 0.577f;
        if (d.Sections != null && d.MaxWaterAcceleration <= 0)
            d.MaxWaterAcceleration = 0.5f;
        if (d.Sections != null && d.AeratedDensity <= 0)
            d.AeratedDensity = 0.6f;
        for (int i = 0; i < _buoyCount; i++)
        if (_buoys[i].Body.Raw == body.Raw)
        {
            _buoys[i].D = d;
            if (d.Sections != null)
                InertiaOf(ref _buoys[i]);
            return;
        }
        if (_buoyCount == _buoys.Length)
            Array.Resize(ref _buoys, _buoys.Length * 2);
        var (mn, mx) = GetBounds(body);
        _buoys[_buoyCount++] = new Buoy { Body = body, D = d, Size = (mx - mn).Length() * 0.5f };
        if (d.Sections != null)
            InertiaOf(ref _buoys[_buoyCount - 1]);
        Rec[body.Index].Flags |= BodyFlags.Buoyant;
        Stats.Buoyant = _buoyCount;
    }
    public void RemoveBuoyancy(BodyHandle body)
    {
        for (int i = 0; i < _buoyCount; i++)
            if (_buoys[i].Body.Raw == body.Raw)
            {
                _buoys[i] = _buoys[--_buoyCount];
                break;
            }
        if (IsAlive(body))
            Rec[body.Index].Flags &= ~BodyFlags.Buoyant;
        Stats.Buoyant = _buoyCount;
    }
    public void SetBuoyancyScale(BodyHandle body, float scale)
    {
        for (int i = 0; i < _buoyCount; i++)
        if (_buoys[i].Body.Raw == body.Raw)
        {
            _buoys[i].D.Scale = scale;
            return;
        }
    }
    /// <summary>How submerged a buoyant body was in the last step (0..1: the points model's mean submersion; the volume model's
    /// fraction of its bounds below the water).</summary>
    public float GetSubmerged(BodyHandle body)
    {
        for (int i = 0; i < _buoyCount; i++)
        if (_buoys[i].Body.Raw == body.Raw)
            return _buoys[i].Submerged;
        return 0;
    }

    private unsafe void StepBuoyancy(float dt)
    {
        var water = Water;
        if (water == null || _buoyCount == 0)
            return;
        // 1. gather every sample point (world) of every awake buoyant body
        int total = 0;
        for (int i = 0; i < _buoyCount; i++)
        {
            ref var b = ref _buoys[i];
            b.Count = 0;
            if (!IsAlive(b.Body))
                continue;
            int need = b.D.Sections != null ? b.D.Sections.Count * 2 : b.D.Points?.Length ?? 3;
            if (total + need > _bPts.Length)
            {
                int n = Math.Max(_bPts.Length * 2, total + need);
                Array.Resize(ref _bPts, n);
                Array.Resize(ref _bSamples, n);
            }
            b.First = total;
            b.Count = need;
            var p = GetPosition(b.Body);
            var q = GetRotation(b.Body);
            if (b.D.Sections is { } hs)
                for (int k = 0; k < hs.Count; k++)
                {
                    // the water line across each section: its port and starboard ends at the design waterline
                    _bPts[total++] = p + Vector3.Transform(new Vector3(-hs.WaterlineHalf[k], hs.SampleY, hs.Z[k]), q);
                    _bPts[total++] = p + Vector3.Transform(new Vector3(hs.WaterlineHalf[k], hs.SampleY, hs.Z[k]), q);
                }
            else if (b.D.Points != null)
                foreach (var lp in b.D.Points)
                    _bPts[total++] = p + Vector3.Transform(lp, q);
            else
            {
                var c = GetCenterOfMass(b.Body);
                float r = MathF.Max(0.25f, b.Size * 0.6f);
                _bPts[total++] = c + new Vector3(r, 0, 0);
                _bPts[total++] = c + new Vector3(-r * 0.5f, 0, r * 0.866f);
                _bPts[total++] = c + new Vector3(-r * 0.5f, 0, -r * 0.866f);
            }
        }
        if (total == 0)
            return;
        // 2. one batch query
        water.SampleMany(_bPts.AsSpan(0, total), Time, _bSamples.AsSpan(0, total));
        // 3. apply (fixed order: deterministic)
        var g = Gravity;
        float gm = g.Length();
        for (int i = 0; i < _buoyCount; i++)
        {
            ref var b = ref _buoys[i];
            if (b.Count == 0)
                continue;
            if (b.D.Sections != null)
                ApplySections(ref b, dt, gm);
            else if (b.D.Points != null)
                ApplyHull(ref b, dt, gm);
            else
                ApplyVolume(ref b, dt, g);
        }
    }

    private unsafe void ApplyHull(ref Buoy b, float dt, float gm)
    {
        var id = b.Body;
        float mass = GetMass(id);
        if (!(mass > 0) || float.IsInfinity(mass))
            return;
        int n = b.Count;
        float mp = mass / n;
        float cd = MathF.Min(1 / dt, b.D.Damping), ch = MathF.Min(1 / dt, b.D.Drag), cl = MathF.Min(1 / dt, b.D.Lateral);
        var q = GetRotation(id);
        var ax = Vector3.Transform(Vector3.UnitX, q);
        var com = GetCenterOfMass(id);
        Vector3 lin = default, ang = default;
        float sub = 0;
        float share = b.D.Density * gm * (b.D.Volume / n) * b.D.Scale;
        for (int k = 0; k < n; k++)
        {
            ref var s = ref _bSamples[b.First + k];
            if (!s.Wet)
                continue;
            var pt = _bPts[b.First + k];
            float d = s.Height - pt.Y;
            if (d <= 0)
                continue;
            float f = MathF.Min(1, d / b.D.FullDepth);
            sub += f;
            var v = GetPointVelocity(id, pt);
            var rel = v - s.Velocity;
            var imp = new Vector3(-ch * rel.X * mp * f * dt, share * f * dt - cd * rel.Y * mp * f * dt, -ch * rel.Z * mp * f * dt);
            if (cl > 0)
            {
                float lat = Vector3.Dot(rel, ax);
                imp += ax * (-cl * lat * mp * f * dt);
            }
            lin += imp;
            ang += Vector3.Cross(pt - com, imp);
        }
        b.Submerged = sub / n;
        if (sub > 0)
        {
            Wake(id);
            AddImpulse(id, lin);
            AddAngularImpulse(id, ang);
        }
    }

    private unsafe void ApplyVolume(ref Buoy b, float dt, Vector3 g)
    {
        ref var s0 = ref _bSamples[b.First];
        ref var s1 = ref _bSamples[b.First + 1];
        ref var s2 = ref _bSamples[b.First + 2];
        int wet = (s0.Wet ? 1 : 0) + (s1.Wet ? 1 : 0) + (s2.Wet ? 1 : 0);
        if (wet == 0)
        {
            b.Submerged = 0;
            return;
        }
        // the local water plane through the three samples (falls back to one sample's own normal)
        Vector3 p0 = _bPts[b.First] with
        {
            Y = s0.Wet ? s0.Height : 0
        }, p1 = _bPts[b.First + 1] with
        {
            Y = s1.Wet ? s1.Height : 0
        }, p2 = _bPts[b.First + 2] with
        {
            Y = s2.Wet ? s2.Height : 0
        };
        Vector3 surf, normal, vel;
        if (wet == 3)
        {
            surf = (p0 + p1 + p2) / 3;
            normal = Vector3.Cross(p2 - p0, p1 - p0);
            normal = normal.Y < 0 ? -normal : normal;
            normal = normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : Vector3.UnitY;
            vel = (s0.Velocity + s1.Velocity + s2.Velocity) / 3;
        }
        else
        {
            ref var s = ref (s0.Wet ? ref s0 : ref (s1.Wet ? ref s1 : ref s2));
            surf = GetCenterOfMass(b.Body) with
            {
                Y = s.Height
            };
            normal = s.Normal.LengthSquared() > 0.5f ? s.Normal : Vector3.UnitY;
            vel = s.Velocity;
        }
        var (mn, mx) = GetBounds(b.Body);
        b.Submerged = Math.Clamp((surf.Y - mn.Y) / MathF.Max(1e-3f, mx.Y - mn.Y), 0, 1);
        if (mn.Y > surf.Y + 0.05f)
            return;
        // Jolt's buoyancy factor is fluid density / body density
        float mass = GetMass(b.Body), vol = Rec[b.Body.Index].Shape?.Volume ?? 0;
        if (!(mass > 0) || float.IsInfinity(mass) || vol <= 0)
            return;
        float factor = b.D.Density / (mass / vol) * b.D.Buoyancy * b.D.Scale;
        var id = b.Body.Id;
        bool sub;
        Locks.LockWrite(in id, out var lk);
        try
        {
            sub = lk.Succeeded && JoltNative.JPH_Body_ApplyBuoyancyImpulse(lk.BodyHandle, &surf, &normal, factor, b.D.LinearDrag, b.D.AngularDrag, &vel, &g, dt);
        }
        finally { Locks.UnlockWrite(in lk); }
        _ = sub;
    }
}

// [wyrdmark-cloth] The engine cloth solver (CPU): extended position-based dynamics with small steps (Macklin et al. 2019,
// "Small Steps in Physics Simulation": many substeps, one constraint iteration each — stiffness independent of the step,
// stable from 30 to 240 Hz frames), kinematic pins interpolated across substeps, long-range attachments, aerodynamic
// drag / lift per triangle in the relative wind (so a running wearer streams the cape back and a ship's sail fills with the
// APPARENT wind), sphere / tapered-capsule / box / plane colliders with friction, optional self-collision, sleeping and a
// frozen pose. BdvEngine.Core (no GPU): one instance steps on one thread; ClothSystem runs many on the job workers.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>[wyrdmark-cloth] How one cloth behaves (plain fields: the inspector edits them; change them any time).</summary>
public sealed class ClothParams
{
    // ── material ──
    /// <summary>Areal density, kg/m² (linen 0.15, wool cape 0.35, hide 0.6, sailcloth 0.4).</summary>
    public float AreaDensity = 0.35f;
    /// <summary>Multiplies the density: heavier cloth hangs and resists the wind (WYRDMARK's cape <c>weight</c>).</summary>
    public float Weight = 1f;
    /// <summary>XPBD compliance (m/N, the inverse stiffness) of stretch, shear and bend constraints. 0 = rigid.</summary>
    public float StretchCompliance = 1e-7f, ShearCompliance = 1e-5f, BendCompliance = 1.5e-3f;
    /// <summary>Velocity damping, 1/s (0.9 ≈ WYRDMARK's 0.985 per 60 Hz step).</summary>
    public float Damping = 0.9f;
    public float GravityScale = 1f;

    // ── aerodynamics (forces per unit area from the RELATIVE wind: wind − cloth velocity) ──
    /// <summary>Quadratic pressure coefficient along the normal (½ρ·C·|v|·(v·n)).</summary>
    public float Drag = 0.03f;
    /// <summary>Linear pressure coefficient along the normal, kg/(m²·s) (keeps light breezes visible).</summary>
    public float LinearDrag = 0.2f;
    /// <summary>Linear drag along the flow, kg/(m²·s) (cloth trails down-wind).</summary>
    public float TangentialDrag = 0.035f;
    /// <summary>Lift coefficient (sails: a flat plate's cos·sin law, perpendicular to the flow).</summary>
    public float Lift;
    /// <summary>Procedural flutter: travelling ripples down the cloth and gust pulses (1 = WYRDMARK's capes, 0 = physics only).</summary>
    public float Flutter = 1f;
    /// <summary>Multiplies the wind (sheltered wearer, a heavy tapestry).</summary>
    public float WindScale = 1f;

    // ── collision ──
    /// <summary>Particle radius against colliders, m.</summary>
    public float Thickness = 0.012f;
    /// <summary>Tangential slip removed on contact (0 = ice, 1 = sticks).</summary>
    public float Friction = 0.45f;
    /// <summary>Passes over the colliders per substep: the first tests every particle, the others only the particles a collider
    /// moved (overlapping body proxies — torso, hips, thighs — push a particle from one into another).</summary>
    public int CollisionPasses = 4;
    /// <summary>A particle that overlaps a collider in the rest pose (a garment authored into a body proxy: WYRDMARK pins its
    /// capes' top row inside the shoulder proxies, under the mantle) ignores that collider instead of fighting it — within
    /// <see cref="RestOverlapReach"/> metres (rest path) of the pins. Decided when the cloth is placed (<see cref="ClothSim.Reset"/>).</summary>
    public bool IgnoreRestOverlaps = true;
    public float RestOverlapReach = 0.3f;
    /// <summary>Particles of this cloth keep <see cref="SelfDistance"/> apart (light: once per step, rest neighbours skipped).</summary>
    public bool SelfCollision;
    public float SelfDistance = 0.04f;

    // ── solver ──
    /// <summary>Substep rate, Hz (each substep = one constraint iteration); a frame takes ⌈dt·rate⌉ substeps (≤ <see cref="MaxSubsteps"/>).</summary>
    public float SubstepHz = 240f;
    public int MaxSubsteps = 8;
    /// <summary>Constraint iterations per substep (1 is the small-steps method; raise for very stiff, very fine cloth).</summary>
    public int Iterations = 1;
    /// <summary>Over-relaxation of the distance constraints on the CPU (successive over-relaxation of the Gauss-Seidel sweep:
    /// 1 = plain; up to ~1.3 converges faster on long free cloths; above ~1.4 it rings). The GPU batch solves plain.</summary>
    public float Relaxation = 1f;
    /// <summary>Long-range attachments: no particle drifts further from its pin than its rest path × the asset's slack.</summary>
    public bool Tethers = true;
    /// <summary>Speed clamp, m/s (a safety net, never reached in normal motion).</summary>
    public float MaxSpeed = 40f;
    /// <summary>How much of the wearer's motion the cloth feels (1 = world space: running streams the cape back; 0 = carried
    /// rigidly with its anchor; between = damped like UE's inertia scale).</summary>
    public float InertiaScale = 1f;
    /// <summary>An anchor jump longer than this (m) in one frame is a teleport: the cloth is carried with it, not dragged.</summary>
    public float TeleportDistance = 2.5f;
    /// <summary>Fixed substeps (1/<see cref="SubstepHz"/>) with an accumulator: the same anchor and wind history gives the
    /// same result whatever the frame pacing. Off: substeps divide each frame evenly.</summary>
    public bool Deterministic;
    /// <summary>Stop simulating when still (anchors unmoved, air calm, every particle slower than <see cref="SleepSpeed"/> for
    /// half a second); wakes on any change.</summary>
    public bool AllowSleep = true;
    public float SleepSpeed = 0.015f;

    public ClothParams Clone() => (ClothParams)MemberwiseClone();
}

/// <summary>[wyrdmark-cloth] Collider shapes the cloth is pushed out of.</summary>
public enum ClothColliderKind : byte
{
    Sphere, Capsule, Box, Plane
}

/// <summary>[wyrdmark-cloth] One collider in WORLD space this frame (body proxies are rebuilt from their joints every frame;
/// the solver interpolates each from its previous frame across the substeps, so fast limbs don't tunnel).</summary>
public struct ClothCollider
{
    public ClothColliderKind Kind;
    /// <summary>Sphere centre / capsule end A / box centre / a point on the plane.</summary>
    public Vector3 A;
    /// <summary>Capsule end B.</summary>
    public Vector3 B;
    /// <summary>Radius (sphere), radius at A and at B (capsule: tapered when they differ).</summary>
    public float RadiusA, RadiusB;
    /// <summary>Box orientation and half extents.</summary>
    public Quaternion Rotation;
    public Vector3 HalfExtents;
    /// <summary>Plane normal (unit; the free side).</summary>
    public Vector3 Normal;

    public static ClothCollider Sphere(Vector3 c, float r) => new() { Kind = ClothColliderKind.Sphere, A = c, B = c, RadiusA = r, RadiusB = r, Rotation = Quaternion.Identity };
    public static ClothCollider Capsule(Vector3 a, Vector3 b, float r) => new() { Kind = ClothColliderKind.Capsule, A = a, B = b, RadiusA = r, RadiusB = r, Rotation = Quaternion.Identity };
    public static ClothCollider Capsule(Vector3 a, Vector3 b, float ra, float rb) => new() { Kind = ClothColliderKind.Capsule, A = a, B = b, RadiusA = ra, RadiusB = rb, Rotation = Quaternion.Identity };
    public static ClothCollider Box(Vector3 centre, Quaternion rotation, Vector3 half) => new() { Kind = ClothColliderKind.Box, A = centre, B = centre, Rotation = rotation, HalfExtents = half };
    public static ClothCollider Plane(Vector3 point, Vector3 normal) => new() { Kind = ClothColliderKind.Plane, A = point, B = point, Normal = Vector3.Normalize(normal), Rotation = Quaternion.Identity };
    /// <summary>Horizontal ground at height <paramref name="y"/>.</summary>
    public static ClothCollider Ground(float y) => Plane(new Vector3(0, y, 0), Vector3.UnitY);
}

/// <summary>[wyrdmark-cloth] What the last step did (per cloth).</summary>
public struct ClothStepStats
{
    public int Substeps;
    /// <summary>Net aerodynamic force on the cloth, N (world): what a sail pulls its ship with.</summary>
    public Vector3 AeroForce;
    /// <summary>Mean relative airspeed over the cloth, m/s.</summary>
    public float AirSpeed;
    /// <summary>Deepest remaining penetration of a free particle into a collider (m, ≥ 0) at the end of the step.</summary>
    public float MaxPenetration;
    /// <summary>Fastest particle, m/s.</summary>
    public float MaxSpeed;
    /// <summary>The step's wall time on its thread, ms.</summary>
    public double Ms;
    public bool Teleported, Slept;
}

/// <summary>
/// [wyrdmark-cloth] One simulated cloth (state of one instance of a <see cref="ClothAsset"/>). The positions are kept relative to
/// <see cref="Origin"/> (the first anchor's position this frame), so a cape 5 km from the world origin simulates at
/// sub-millimetre precision. Per frame: <see cref="SetAnchor"/> for every anchor slot (world matrices),
/// <see cref="SetColliders"/>, then <see cref="Step"/> (any thread), then <see cref="WriteVertices"/>. Allocation-free after
/// construction.
/// </summary>
public sealed class ClothSim
{
    public readonly ClothAsset Asset;
    public ClothParams Params;
    /// <summary>The wind it feels (null = still air).</summary>
    public WindField? Wind;
    /// <summary>World position the particle positions are relative to.</summary>
    public Vector3 Origin;
    /// <summary>Particle positions (relative to <see cref="Origin"/>), velocities (world, m/s).</summary>
    public readonly Vector3[] X, V;
    private readonly Vector3[] _xp, _acc, _wind, _pinA, _pinB, _n;
    private readonly float[] _invMass, _flutter;
    /// <summary>Pinned particles in their anchor's local space (from the rest pose and <see cref="AnchorRestInverse"/>).</summary>
    public readonly Vector3[] PinLocal;
    /// <summary>Per anchor slot: the inverse of the anchor's world matrix AT REST (a skin's inverse bind matrix): rest (asset
    /// space) → anchor-local.</summary>
    public readonly Matrix4x4[] AnchorRestInverse;
    private readonly Matrix4x4[] _anchorPrev, _anchorCur;
    private readonly bool[] _anchorSet;
    private ClothCollider[] _colPrev, _colCur, _colSub;
    private int _colCount, _colPrevCount;
    private Vector3[] _colOldA, _colOldB;   // substep-start collider ends (friction: the surface's own motion)
    public ClothStepStats Stats;
    private bool _placed, _sleeping, _frozen;
    private int _still;
    private double _acc0;
    private float _windMax, _rate = 1;
    private readonly ulong[] _exclude;   // per particle: colliders it ignores (bit = collider index < 64)
    /// <summary>Colliders particle <paramref name="i"/> ignores (rest overlaps), as a bit mask over the collider order.</summary>
    public ulong ExcludedColliders(int i) => _exclude[i];
    /// <summary>Measure <see cref="ClothStepStats.MaxPenetration"/> after every step (the gate; costs a collider pass).</summary>
    public bool Measure;
    // self-collision scratch
    private readonly int[] _cellOf, _order, _cellStart;
    /// <summary>Frozen pose (see <see cref="Freeze"/>): positions in the first anchor's local space.</summary>
    private readonly Vector3[] _frozenLocal;

    public bool IsSleeping => _sleeping;
    public bool IsFrozen => _frozen;
    public bool IsPlaced => _placed;
    public int ColliderCount => _colCount;

    public ClothSim(ClothAsset asset, ClothParams? p = null, WindField? wind = null)
    {
        Asset = asset;
        Params = p ?? new ClothParams();
        Wind = wind;
        int n = asset.ParticleCount, s = Math.Max(1, asset.AnchorSlots);
        X = new Vector3[n];
        V = new Vector3[n];
        _xp = new Vector3[n];
        _acc = new Vector3[n];
        _wind = new Vector3[n];
        _pinA = new Vector3[n];
        _pinB = new Vector3[n];
        _n = new Vector3[n];
        _invMass = new float[n];
        _flutter = new float[n];
        PinLocal = new Vector3[n];
        _frozenLocal = new Vector3[n];
        _exclude = new ulong[n];
        AnchorRestInverse = new Matrix4x4[s];
        _anchorPrev = new Matrix4x4[s];
        _anchorCur = new Matrix4x4[s];
        _anchorSet = new bool[s];
        for (int i = 0; i < s; i++)
        {
            AnchorRestInverse[i] = Matrix4x4.Identity;
            _anchorPrev[i] = _anchorCur[i] = Matrix4x4.Identity;
        }
        _colPrev = new ClothCollider[16];
        _colCur = new ClothCollider[16];
        _colSub = new ClothCollider[16];
        _colOldA = new Vector3[16];
        _colOldB = new Vector3[16];
        _cellOf = new int[n];
        _order = new int[n];
        _cellStart = new int[HashSize + 1];
        RecomputePins();
    }

    /// <summary>Particle i's anchor slot (its pin's, else the slot of the pin it tethers to, else 0).</summary>
    public int SlotOf(int i)
    {
        int p = Asset.Pin[i];
        if (p != 0)
            return p - 1;
        int t = Asset.TetherTo[i];
        return t >= 0 && Asset.Pin[t] != 0 ? Asset.Pin[t] - 1 : 0;
    }

    /// <summary>Recompute <see cref="PinLocal"/> from the rest pose and <see cref="AnchorRestInverse"/> (after changing those).</summary>
    public void RecomputePins()
    {
        for (int i = 0; i < Asset.ParticleCount; i++)
            PinLocal[i] = Vector3.Transform(Asset.Rest[i], AnchorRestInverse[SlotOf(i)]);
    }

    /// <summary>Set a particle's position in its anchor's local space directly (fitting a garment to another body: WYRDMARK
    /// scales its capes' rest layout by the hero's proportions).</summary>
    public void SetPinLocal(int i, Vector3 local) => PinLocal[i] = local;

    /// <summary>This frame's world matrix of anchor <paramref name="slot"/> (row-vector convention, as <see cref="SimObject.WorldMatrix"/>).</summary>
    public void SetAnchor(int slot, in Matrix4x4 world)
    {
        if (!_anchorSet[slot])
        {
            _anchorPrev[slot] = world;
            _anchorSet[slot] = true;
        }
        _anchorCur[slot] = world;
    }
    public Matrix4x4 Anchor(int slot) => _anchorCur[slot];

    /// <summary>This frame's colliders (world). The previous frame's set is kept for the substep interpolation (matched by
    /// index: keep the order stable).</summary>
    public void SetColliders(ReadOnlySpan<ClothCollider> colliders)
    {
        if (colliders.Length > _colCur.Length)
        {
            int cap = Math.Max(colliders.Length, _colCur.Length * 2);
            Array.Resize(ref _colPrev, cap);
            Array.Resize(ref _colCur, cap);
            Array.Resize(ref _colSub, cap);
            Array.Resize(ref _colOldA, cap);
            Array.Resize(ref _colOldB, cap);
            Array.Resize(ref _gpuColEnd, cap);
        }
        (_colPrev, _colCur) = (_colCur, _colPrev);
        _colPrevCount = _colCount;
        colliders.CopyTo(_colCur);
        _colCount = colliders.Length;
        if (_colPrevCount != _colCount)
        {
            Array.Copy(_colCur, _colPrev, _colCount);
            _colPrevCount = _colCount;
        }
    }

    /// <summary>Forget the motion history and place the cloth at its rest pose around its anchors, then settle it
    /// (<paramref name="settleSteps"/> steps of 1/60 s in a damped wind). Called on the first step and after a teleport.</summary>
    public void Reset(int settleSteps = 24)
    {
        int n = Asset.ParticleCount;
        Origin = _anchorCur[0].Translation;
        for (int s = 0; s < _anchorPrev.Length; s++)
            _anchorPrev[s] = _anchorCur[s];
        Array.Copy(_colCur, _colPrev, _colCount);
        _colPrevCount = _colCount;
        for (int i = 0; i < n; i++)
        {
            X[i] = Vector3.Transform(PinLocal[i], _anchorCur[SlotOf(i)]) - Origin;
            V[i] = Vector3.Zero;
        }
        _placed = true;
        _sleeping = false;
        _frozen = false;
        _still = 0;
        _acc0 = 0;
        ComputeRestOverlaps();
        for (int k = 0; k < settleSteps; k++)
            StepCore(1f / 60f, windScale: 0.3f, settle: true);
    }

    private void ComputeRestOverlaps()
    {
        Array.Clear(_exclude);
        if (!Params.IgnoreRestOverlaps)
            return;
        var A = Asset;
        float reach = Params.RestOverlapReach;
        for (int c = 0; c < Math.Min(64, _colCount); c++)
        {
            var col = _colCur[c];
            col.A -= Origin;
            col.B -= Origin;
            if (col.Kind == ClothColliderKind.Plane)
                continue;
            for (int i = 0; i < A.ParticleCount; i++)
            {
                if (A.Pin[i] != 0 || A.FlowDist[i] > reach)
                    continue;
                if (Depth(col, X[i]) > 0)
                    _exclude[i] |= 1ul << c;
            }
        }
    }
    /// <summary>How deep <paramref name="p"/> is inside <paramref name="col"/> (≤ 0 outside), m — the collider's own surface.</summary>
    private static float Depth(in ClothCollider col, Vector3 p)
    {
        switch (col.Kind)
        {
            case ClothColliderKind.Sphere:
            case ClothColliderKind.Capsule:
                {
                    var ab = col.B - col.A;
                    float l = ab.LengthSquared();
                    float t = l > 1e-12f ? Math.Clamp(Vector3.Dot(p - col.A, ab) / l, 0, 1) : 0;
                    return col.RadiusA + (col.RadiusB - col.RadiusA) * t - Vector3.Distance(p, col.A + ab * t);
                }
            case ClothColliderKind.Box:
                {
                    var lp = Vector3.Transform(p - col.A, Quaternion.Conjugate(col.Rotation));
                    var he = col.HalfExtents;
                    return MathF.Min(he.X - MathF.Abs(lp.X), MathF.Min(he.Y - MathF.Abs(lp.Y), he.Z - MathF.Abs(lp.Z)));
                }
            default:
                return -Vector3.Dot(p - col.A, col.Normal);
        }
    }

    /// <summary>Carry the cloth rigidly with its first anchor from now on (off-screen / far LOD): no simulation, its pose
    /// kept in the anchor's space. <see cref="Unfreeze"/> (or the next <see cref="Step"/> after it) resumes from that pose.</summary>
    public void Freeze()
    {
        if (_frozen || !_placed)
            return;
        Matrix4x4.Invert(_anchorCur[0], out var inv);
        for (int i = 0; i < X.Length; i++)
            _frozenLocal[i] = Vector3.Transform(Origin + X[i], inv);
        _frozen = true;
    }
    public void Unfreeze()
    {
        if (!_frozen)
            return;
        _frozen = false;
        CarryFrozen();
        for (int i = 0; i < V.Length; i++)
            V[i] = Vector3.Zero;
        for (int s = 0; s < _anchorPrev.Length; s++)
            _anchorPrev[s] = _anchorCur[s];
        Array.Copy(_colCur, _colPrev, _colCount);
    }
    /// <summary>While frozen: place the pose with the anchor's current matrix (call once per frame instead of
    /// <see cref="Step"/>).</summary>
    public void CarryFrozen()
    {
        Origin = _anchorCur[0].Translation;
        for (int i = 0; i < X.Length; i++)
            X[i] = Vector3.Transform(_frozenLocal[i], _anchorCur[0]) - Origin;
        for (int s = 0; s < _anchorPrev.Length; s++)
            _anchorPrev[s] = _anchorCur[s];
    }

    /// <summary>Skip simulating this frame but carry the whole cloth rigidly with its first anchor's motion since the last
    /// step (a far LOD frame): it never trails behind its wearer.</summary>
    public void CarryWithAnchor()
    {
        if (!_placed)
            return;
        Matrix4x4.Invert(_anchorPrev[0], out var inv);
        var rel = inv * _anchorCur[0];
        var newOrigin = _anchorCur[0].Translation;
        for (int i = 0; i < X.Length; i++)
        {
            X[i] = Vector3.Transform(Origin + X[i], rel) - newOrigin;
            V[i] = Vector3.TransformNormal(V[i], rel);
        }
        Origin = newOrigin;
        for (int s = 0; s < _anchorPrev.Length; s++)
            _anchorPrev[s] = _anchorCur[s];
        Array.Copy(_colCur, _colPrev, _colCount);
    }

    // ── resolution LOD: hand the state between a cloth and its coarse version ──
    /// <summary>Take over <paramref name="fine"/>'s state (this = its asset's <see cref="ClothAsset.Coarse"/>): origin, anchors,
    /// colliders, pins and the particles that coincide.</summary>
    public void TakeCoarseFrom(ClothSim fine)
    {
        var map = fine.Asset.CoarseToFine!;
        CopyFrame(fine);
        for (int k = 0; k < X.Length; k++)
        {
            X[k] = fine.X[map[k]];
            V[k] = fine.V[map[k]];
            PinLocal[k] = fine.PinLocal[map[k]];
            _exclude[k] = fine._exclude[map[k]];
        }
        _placed = fine._placed;
        _frozen = false;
        _sleeping = false;
        _still = 0;
    }
    /// <summary>Fill this (fine) cloth from its coarse version by bilinear interpolation (positions and velocities).</summary>
    public void InterpolateFrom(ClothSim coarse, bool takeFrame)
    {
        var idx = Asset.CoarseIndex!;
        var w = Asset.CoarseWeight!;
        if (takeFrame)
        {
            CopyFrame(coarse);
            _placed = coarse._placed;
            _frozen = false;
            _sleeping = false;
            _still = 0;
        }
        for (int i = 0; i < X.Length; i++)
        {
            int o = i * 4;
            X[i] = coarse.X[idx[o]] * w[o] + coarse.X[idx[o + 1]] * w[o + 1] + coarse.X[idx[o + 2]] * w[o + 2] + coarse.X[idx[o + 3]] * w[o + 3];
            if (takeFrame)
                V[i] = coarse.V[idx[o]] * w[o] + coarse.V[idx[o + 1]] * w[o + 1] + coarse.V[idx[o + 2]] * w[o + 2] + coarse.V[idx[o + 3]] * w[o + 3];
        }
        if (!takeFrame)
            Origin = coarse.Origin;
    }
    private void CopyFrame(ClothSim o)
    {
        Origin = o.Origin;
        Array.Copy(o._anchorPrev, _anchorPrev, Math.Min(_anchorPrev.Length, o._anchorPrev.Length));
        Array.Copy(o._anchorCur, _anchorCur, Math.Min(_anchorCur.Length, o._anchorCur.Length));
        Array.Copy(o._anchorSet, _anchorSet, Math.Min(_anchorSet.Length, o._anchorSet.Length));
        Array.Copy(o.AnchorRestInverse, AnchorRestInverse, Math.Min(AnchorRestInverse.Length, o.AnchorRestInverse.Length));
        if (_colCur.Length < o._colCount)
        {
            int cap = o._colCur.Length;
            Array.Resize(ref _colPrev, cap);
            Array.Resize(ref _colCur, cap);
            Array.Resize(ref _colSub, cap);
            Array.Resize(ref _colOldA, cap);
            Array.Resize(ref _colOldB, cap);
            Array.Resize(ref _gpuColEnd, cap);
        }
        Array.Copy(o._colCur, _colCur, o._colCount);
        Array.Copy(o._colPrev, _colPrev, o._colCount);
        _colCount = o._colCount;
        _colPrevCount = o._colPrevCount;
        Params = o.Params;
        Wind = o.Wind;
        Measure = o.Measure;
    }

    /// <summary>Wake a sleeping cloth (an impulse, a changed parameter).</summary>
    public void Wake()
    {
        _sleeping = false;
        _still = 0;
    }

    /// <summary>Advance by <paramref name="dt"/> seconds (clamped to 1/15 s). Any thread; touches only this instance (and reads
    /// the wind's published snapshot).</summary>
    public void Step(float dt, float rateScale = 1f)
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        Stats.Teleported = false;
        Stats.Slept = false;
        if (!(dt > 0) || !float.IsFinite(dt))
            return;
        dt = MathF.Min(dt, 1f / 15f);
        if (!_placed)
        {
            Reset();
            Stats.Ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return;
        }
        if (_frozen)
        {
            CarryFrozen();
            Stats.Ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return;
        }
        if (_sleeping && !WakeTest())
        {
            RigidFollowSleep();
            Stats.Slept = true;
            Stats.Ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            return;
        }
        _rate = rateScale;
        StepCore(dt, 1f, settle: false);
        _rate = 1;
        Stats.Ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    private bool WakeTest()
    {
        for (int s = 0; s < _anchorCur.Length; s++)
            if (Vector3.DistanceSquared(_anchorCur[s].Translation, _anchorPrev[s].Translation) > 1e-8f || !RotSame(_anchorCur[s], _anchorPrev[s]))
            {
                _sleeping = false;
                _still = 0;
                return true;
            }
        if (Wind != null && (Wind.Sample(Origin + X[0]).Velocity * Params.WindScale).LengthSquared() > 0.35f * 0.35f)
        {
            _sleeping = false;
            _still = 0;
            return true;
        }
        for (int c = 0; c < _colCount; c++)
        if (Vector3.DistanceSquared(_colCur[c].A, _colPrev[c].A) > 1e-8f || Vector3.DistanceSquared(_colCur[c].B, _colPrev[c].B) > 1e-8f)
        {
            _sleeping = false;
            _still = 0;
            return true;
        }
        return false;
    }
    private static bool RotSame(in Matrix4x4 a, in Matrix4x4 b) => MathF.Abs(a.M11 - b.M11) + MathF.Abs(a.M12 - b.M12) + MathF.Abs(a.M21 - b.M21) + MathF.Abs(a.M22 - b.M22) + MathF.Abs(a.M31 - b.M31) + MathF.Abs(a.M33 - b.M33) < 1e-6f;
    private void RigidFollowSleep()
    {
        for (int s = 0; s < _anchorPrev.Length; s++)
            _anchorPrev[s] = _anchorCur[s];
        Array.Copy(_colCur, _colPrev, _colCount);
    }

    private void StepCore(float dt, float windScale, bool settle)
    {
        var P = Params;
        var A = Asset;
        int n = A.ParticleCount;
        // ── the frame: origin follows the first anchor; a jump beyond TeleportDistance carries the cloth along ──
        var newOrigin = _anchorCur[0].Translation;
        var shift = newOrigin - Origin;
        float inertia = Math.Clamp(P.InertiaScale, 0, 1);
        bool teleport = !settle && shift.LengthSquared() > P.TeleportDistance * P.TeleportDistance;
        if (teleport)
        {
            Stats.Teleported = true;
            Matrix4x4.Invert(_anchorPrev[0], out var inv);
            var rel = inv * _anchorCur[0];
            for (int i = 0; i < n; i++)
            {
                X[i] = Vector3.Transform(Origin + X[i], rel) - newOrigin;
                V[i] = Vector3.TransformNormal(V[i], rel);
            }
            for (int s = 0; s < _anchorPrev.Length; s++)
                _anchorPrev[s] = _anchorCur[s];
            Array.Copy(_colCur, _colPrev, _colCount);
            inertia = 1;   // (already carried)
            shift = Vector3.Zero;
        }
        // positions keep their world place (inertia 1) or ride with the frame (0); after a teleport carry the frame's start
        // is already the new place
        var prevOff = teleport ? newOrigin : Origin + shift * inertia;   // where "relative" pointed at the frame's start
        if (!teleport)
        for (int i = 0; i < n; i++)
            X[i] -= shift * inertia;
        Origin = newOrigin;
        var frameVel = settle ? Vector3.Zero : shift * (1 - inertia) / dt;
        // ── substeps ──
        int ns;
        float h;
        if (P.Deterministic && !settle)
        {
            h = 1f / MathF.Max(30f, P.SubstepHz);
            _acc0 += dt;
            ns = (int)Math.Floor(_acc0 / h + 1e-6);
            ns = Math.Min(ns, Math.Max(1, P.MaxSubsteps));
            _acc0 = Math.Max(0, _acc0 - ns * h);
            if (_acc0 > h)
                _acc0 = 0;   // (more than MaxSubsteps behind: drop the rest, as a frame cap does)
        }
        else
        {
            ns = Math.Clamp((int)MathF.Ceiling(dt * P.SubstepHz * _rate - 1e-4f), 1, Math.Max(1, P.MaxSubsteps));
            h = dt / ns;
        }
        Stats.Substeps = ns;
        // pins at both ends of the frame (relative to the new origin; the start one in the old frame's terms)
        for (int i = 0; i < n; i++)
        {
            int pin = A.Pin[i];
            if (pin == 0)
                continue;
            _pinA[i] = Vector3.Transform(PinLocal[i], _anchorPrev[pin - 1]) - prevOff;
            _pinB[i] = Vector3.Transform(PinLocal[i], _anchorCur[pin - 1]) - newOrigin;
        }
        // colliders: same treatment (relative, start + end)
        for (int c = 0; c < _colCount; c++)
        {
            _colPrev[c].A -= prevOff;
            _colPrev[c].B -= prevOff;
            _colCur[c].A -= newOrigin;
            _colCur[c].B -= newOrigin;
        }
        // masses
        float dens = MathF.Max(1e-4f, P.AreaDensity * MathF.Max(0.05f, P.Weight));
        for (int i = 0; i < n; i++)
            _invMass[i] = A.Pin[i] != 0 ? 0 : 1f / (A.Area[i] * dens);
        // wind at every particle (once per frame) with the procedural flutter
        SampleWind(windScale, dt, settle);
        float gy = -9.81f * P.GravityScale;
        float keepPerSub = MathF.Exp(-MathF.Max(0, P.Damping) * h);
        float maxV = MathF.Max(1, P.MaxSpeed);
        Stats.AeroForce = Vector3.Zero;
        Stats.AirSpeed = 0;
        for (int k = 0; k < ns; k++)
        {
            float a1 = (k + 1) / (float)ns;
            float a0 = k / (float)ns;
            InterpColliders(a0, a1);
            Aero(frameVel, k == ns - 1);
            // predict
            for (int i = 0; i < n; i++)
            {
                _xp[i] = X[i];
                if (A.Pin[i] != 0)
                {
                    X[i] = Vector3.Lerp(_pinA[i], _pinB[i], a1);
                    continue;
                }
                var v = V[i] + new Vector3(_acc[i].X, _acc[i].Y + gy, _acc[i].Z) * h;
                v *= keepPerSub;
                float s2 = v.LengthSquared();
                if (s2 > maxV * maxV)
                    v *= maxV / MathF.Sqrt(s2);
                V[i] = v;
                X[i] += v * h;
            }
            // constraints
            float ih2 = 1f / (h * h);
            float aS = P.StretchCompliance * ih2, aSh = P.ShearCompliance * ih2, aB = P.BendCompliance * ih2;
            for (int it = 0; it < Math.Max(1, P.Iterations); it++)
                SolveDistances(aS, aSh, aB, P.Relaxation);
            if (P.Tethers)
                SolveTethers();
            if (P.SelfCollision && k == ns - 1)
                SelfCollide();
            Collide(h, all: true);
            for (int cp = 1; cp < P.CollisionPasses && _touchedCount > 0; cp++)
                Collide(h, all: false);
            // velocities
            float ih = 1f / h;
            for (int i = 0; i < n; i++)
                V[i] = (X[i] - _xp[i]) * ih;
        }
        // back to world-relative-to-new-origin colliders for the next frame's "previous"
        for (int c = 0; c < _colCount; c++)
        {
            _colCur[c].A += newOrigin;
            _colCur[c].B += newOrigin;
        }
        for (int s = 0; s < _anchorPrev.Length; s++)
            _anchorPrev[s] = _anchorCur[s];
        Array.Copy(_colCur, _colPrev, _colCount);
        _colPrevCount = _colCount;
        // NaN guard: a cloth that blew up is put back at rest (never seen in the gate; a safety net)
        float vmax2 = 0;
        bool bad = false;
        for (int i = 0; i < n; i++)
        {
            float s2 = V[i].LengthSquared();
            if (!(s2 < 1e12f) || !float.IsFinite(X[i].X + X[i].Y + X[i].Z))
            {
                bad = true;
                break;
            }
            vmax2 = MathF.Max(vmax2, s2);
        }
        if (bad)
        {
            _placed = false;
            Reset(0);
            return;
        }
        Stats.MaxSpeed = MathF.Sqrt(vmax2);
        Stats.MaxPenetration = settle || !Measure ? 0 : MeasurePenetration();
        if (!settle && P.AllowSleep)
        {
            bool calm = _windMax <= 0.35f;
            if (calm && Stats.MaxSpeed < P.SleepSpeed)
            {
                if (++_still > 30)
                {
                    _sleeping = true;
                    for (int i = 0; i < n; i++)
                        V[i] = Vector3.Zero;
                }
            }
            else
                _still = 0;
        }
    }

    private void SampleWind(float windScale, float dt, bool settle)
    {
        var A = Asset;
        int n = A.ParticleCount;
        var P = Params;
        if (Wind == null)
        {
            for (int i = 0; i < n; i++)
                _wind[i] = Vector3.Zero;
            _windMax = 0;
            return;
        }
        var snap = Wind.Current;
        float ws = P.WindScale * windScale;
        // a cloth much smaller than the eddies feels one wind (sampled at its centre): the flutter varies it per particle
        var bmn = new Vector3(float.MaxValue);
        var bmx = new Vector3(float.MinValue);
        for (int i = 0; i < n; i++)
        {
            bmn = Vector3.Min(bmn, X[i]);
            bmx = Vector3.Max(bmx, X[i]);
        }
        bool one = (bmx - bmn).Length() < 0.4f / MathF.Max(1e-3f, snap.InvScale);
        var w1 = one ? WindField.Sample(snap, Origin + (bmn + bmx) * 0.5f).Velocity * ws : Vector3.Zero;
        _windMax = 0;
        // the flutter clock follows the wind's (shared by every cloth: neighbouring banners ripple in step with the gusts)
        double tw = snap.Time;
        float strength = MathF.Max(0, (snap.MeanSpeed - 0.6f) / 18f);
        float fl = 4 + 5 * MathF.Min(1, strength);
        float ph1 = (float)((tw * fl) % (Math.PI * 2)), ph2 = (float)((tw * 1.9) % (Math.PI * 2)), ph3 = (float)((tw * 11) % (Math.PI * 2));
        float fa = P.Flutter;
        for (int i = 0; i < n; i++)
        {
            var ws0 = one ? w1 : WindField.Sample(snap, Origin + X[i]).Velocity * ws;
            if (fa > 0)
            {
                // WYRDMARK's flutter (armor/cloth.ts): rows → rest path from the pins (≈ 7.5 rad/m), columns → distance from the
                // centre line (≈ 5 rad/m)
                float d = A.FlowDist[i], sd = A.FlowSide[i];
                float f = 0.5f * MathF.Sin(ph1 - d * 7.5f + sd * 5f) * MathF.Sin(ph2 - d * 3.75f) + 0.22f * MathF.Sin(ph3 + d * 11.4f + sd * 21f);
                f *= fa;
                float sp = ws0.Length();
                ws0 = ws0 * (1 + f) + new Vector3(0, f * sp * 0.25f, 0);
            }
            _wind[i] = ws0;
            _windMax = MathF.Max(_windMax, ws0.Length());
        }
    }

    // aerodynamics per triangle in the relative wind; per-particle accelerations into _acc
    private void Aero(Vector3 frameVel, bool record)
    {
        var A = Asset;
        var P = Params;
        int n = A.ParticleCount;
        for (int i = 0; i < n; i++)
            _acc[i] = Vector3.Zero;
        var T = A.Tris;
        const float halfRho = 0.5f * 1.225f;
        float qd = P.Drag * halfRho, lin = P.LinearDrag, tan = P.TangentialDrag, lift = P.Lift * halfRho;
        Vector3 total = Vector3.Zero;
        float air = 0;
        for (int t = 0; t + 2 < T.Length; t += 3)
        {
            int a = T[t], b = T[t + 1], c = T[t + 2];
            var cr = Vector3.Cross(X[b] - X[a], X[c] - X[a]);
            float l2 = cr.LengthSquared();
            if (l2 < 1e-14f)
                continue;
            float inv = 1f / MathF.Sqrt(l2);
            var nrm = cr * inv;
            float area = 0.5f / inv;
            var vrel = (_wind[a] + _wind[b] + _wind[c] - V[a] - V[b] - V[c]) * (1f / 3f) - frameVel;
            float sp = vrel.Length();
            if (sp < 1e-5f)
                continue;
            float vn = Vector3.Dot(vrel, nrm);
            var f = nrm * (vn * (qd * sp + lin) * area) + (vrel - nrm * vn) * (tan * area);
            if (lift != 0)
                f += (nrm - vrel * (vn / (sp * sp))) * (lift * area * sp * vn);
            var f3 = f * (1f / 3f);
            _acc[a] += f3;
            _acc[b] += f3;
            _acc[c] += f3;
            if (record)
            {
                total += f;
                air += sp;
            }
        }
        for (int i = 0; i < n; i++)
            _acc[i] *= _invMass[i];
        if (record)
        {
            Stats.AeroForce = total;
            Stats.AirSpeed = air / Math.Max(1, T.Length / 3);
        }
    }

    private void SolveDistances(float aS, float aSh, float aB, float omega)
    {
        var A = Asset;
        var ca = A.ConA;
        var cb = A.ConB;
        var rl = A.ConRest;
        var kd = A.ConKind;
        var w = _invMass;
        var order = A.SolveOrder;
        for (int oq = 0; oq < order.Length; oq++)
        {
            int q = order[oq];
            int a = ca[q], b = cb[q];
            float wa = w[a], wb = w[b], ws = wa + wb;
            if (ws <= 0)
                continue;
            var d = X[b] - X[a];
            float len2 = d.LengthSquared();
            if (len2 < 1e-16f)
                continue;
            float len = MathF.Sqrt(len2);
            float alpha = kd[q] == ClothConstraintKind.Stretch ? aS : kd[q] == ClothConstraintKind.Shear ? aSh : aB;
            float dl = omega * (len - rl[q]) / ((ws + alpha) * len);
            X[a] += d * (dl * wa);
            X[b] -= d * (dl * wb);
        }
    }

    private void SolveTethers()
    {
        var A = Asset;
        var to = A.TetherTo;
        var tl = A.TetherLength;
        for (int i = 0; i < to.Length; i++)
        {
            int p = to[i];
            if (p < 0)
                continue;
            var d = X[i] - X[p];
            float l2 = d.LengthSquared(), m = tl[i];
            if (l2 > m * m)
                X[i] = X[p] + d * (m / MathF.Sqrt(l2));
        }
    }

    private void InterpColliders(float a0, float a1)
    {
        for (int c = 0; c < _colCount; c++)
        {
            ref readonly var p = ref _colPrev[c];
            ref readonly var q = ref _colCur[c];
            ref var s = ref _colSub[c];
            s = q;
            s.A = Vector3.Lerp(p.A, q.A, a1);
            s.B = Vector3.Lerp(p.B, q.B, a1);
            _colOldA[c] = Vector3.Lerp(p.A, q.A, a0);
            _colOldB[c] = Vector3.Lerp(p.B, q.B, a0);
            if (q.Kind == ClothColliderKind.Box)
                s.Rotation = Quaternion.Normalize(Quaternion.Lerp(p.Rotation, q.Rotation, a1));
        }
    }

    private int[] _touched = Array.Empty<int>(), _touchedNext = Array.Empty<int>();
    private byte[] _touchMark = Array.Empty<byte>();
    private int _touchedCount;
    private void Collide(float h, bool all)
    {
        var A = Asset;
        int n = A.ParticleCount;
        var P = Params;
        float th = P.Thickness, fr = Math.Clamp(P.Friction, 0, 1);
        if (_touched.Length < n)
        {
            _touched = new int[n];
            _touchedNext = new int[n];
            _touchMark = new byte[n];
        }
        // this pass's particles: every free one, or the ones a collider moved in the previous pass
        int count = all ? n : _touchedCount;
        if (!all)
        {
            (_touched, _touchedNext) = (_touchedNext, _touched);
        }
        int next = 0;
        Array.Clear(_touchMark, 0, n);
        for (int c = 0; c < _colCount; c++)
        {
            ref readonly var col = ref _colSub[c];
            var oa = _colOldA[c];
            var ob = _colOldB[c];
            switch (col.Kind)
            {
                case ClothColliderKind.Sphere:
                case ClothColliderKind.Capsule:
                    {
                        var a = col.A;
                        var ab = col.B - col.A;
                        float abl = ab.LengthSquared();
                        float invAb = abl > 1e-12f ? 1f / abl : 0;
                        float rmax = MathF.Max(col.RadiusA, col.RadiusB) + th;
                        var ma = Vector3.Min(col.A, col.B) - new Vector3(rmax);
                        var mb = Vector3.Max(col.A, col.B) + new Vector3(rmax);
                        var da = col.A - oa;
                        var db = col.B - ob;
                        for (int ii = 0; ii < count; ii++)
                        {
                            int i = all ? ii : _touched[ii];
                            if (A.Pin[i] != 0 || (c < 64 && (_exclude[i] >> c & 1) != 0))
                                continue;
                            var p = X[i];
                            if (p.X < ma.X || p.Y < ma.Y || p.Z < ma.Z || p.X > mb.X || p.Y > mb.Y || p.Z > mb.Z)
                                continue;
                            var ap = p - a;
                            float t = Math.Clamp(Vector3.Dot(ap, ab) * invAb, 0, 1);
                            var cpt = a + ab * t;
                            float r = col.RadiusA + (col.RadiusB - col.RadiusA) * t + th;
                            var d = p - cpt;
                            float d2 = d.LengthSquared();
                            if (d2 >= r * r)
                                continue;
                            float dist = MathF.Sqrt(d2);
                            Vector3 nrm;
                            // deep inside (a fast limb swept over it): leave on the side the particle came from
                            var back = _xp[i] - cpt;
                            float bl = back.Length();
                            if (dist < r * 0.35f && bl > dist + 1e-5f)
                                nrm = back / bl;
                            else if (dist > 1e-7f)
                                nrm = d / dist;
                            else
                                nrm = Vector3.UnitY;
                            var np = cpt + nrm * r;
                            // friction against the surface's own motion this substep
                            var surf = da + (db - da) * t;
                            var disp = np - _xp[i] - surf;
                            var tang = disp - nrm * Vector3.Dot(disp, nrm);
                            X[i] = np - tang * fr;
                            if (_touchMark[i] == 0)
                            {
                                _touchMark[i] = 1;
                                _touchedNext[next++] = i;
                            }
                        }
                        break;
                    }
                case ClothColliderKind.Box:
                    {
                        var inv = Quaternion.Conjugate(col.Rotation);
                        var he = col.HalfExtents;
                        var ctr = col.A;
                        var mv = col.A - oa;
                        float reach = he.Length() + th;
                        for (int ii = 0; ii < count; ii++)
                        {
                            int i = all ? ii : _touched[ii];
                            if (A.Pin[i] != 0 || (c < 64 && (_exclude[i] >> c & 1) != 0))
                                continue;
                            var w = X[i] - ctr;
                            if (w.LengthSquared() > reach * reach)
                                continue;
                            var l = Vector3.Transform(w, inv);
                            var q = Vector3.Clamp(l, -he, he);
                            var outv = l - q;
                            float o2 = outv.LengthSquared();
                            Vector3 ln, lp;
                            if (o2 > 0)
                            {
                                if (o2 >= th * th)
                                    continue;
                                float o = MathF.Sqrt(o2);
                                ln = outv / o;
                                lp = q + ln * th;
                            }
                            else
                            {
                                // inside: out through the nearest face
                                float dx = he.X - MathF.Abs(l.X), dy = he.Y - MathF.Abs(l.Y), dz = he.Z - MathF.Abs(l.Z);
                                if (dx <= dy && dx <= dz)
                                {
                                    ln = new Vector3(MathF.Sign(l.X) is 0 ? 1 : MathF.Sign(l.X), 0, 0);
                                    lp = new Vector3(ln.X * (he.X + th), l.Y, l.Z);
                                }
                                else if (dy <= dz)
                                {
                                    ln = new Vector3(0, MathF.Sign(l.Y) is 0 ? 1 : MathF.Sign(l.Y), 0);
                                    lp = new Vector3(l.X, ln.Y * (he.Y + th), l.Z);
                                }
                                else
                                {
                                    ln = new Vector3(0, 0, MathF.Sign(l.Z) is 0 ? 1 : MathF.Sign(l.Z));
                                    lp = new Vector3(l.X, l.Y, ln.Z * (he.Z + th));
                                }
                            }
                            var nrm = Vector3.Transform(ln, col.Rotation);
                            var np = ctr + Vector3.Transform(lp, col.Rotation);
                            var disp = np - _xp[i] - mv;
                            var tang = disp - nrm * Vector3.Dot(disp, nrm);
                            X[i] = np - tang * fr;
                            if (_touchMark[i] == 0)
                            {
                                _touchMark[i] = 1;
                                _touchedNext[next++] = i;
                            }
                        }
                        break;
                    }
                case ClothColliderKind.Plane:
                    {
                        var nrm = col.Normal;
                        var pt = col.A;
                        var mv = col.A - oa;
                        for (int ii = 0; ii < count; ii++)
                        {
                            int i = all ? ii : _touched[ii];
                            if (A.Pin[i] != 0 || (c < 64 && (_exclude[i] >> c & 1) != 0))
                                continue;
                            float d = Vector3.Dot(X[i] - pt, nrm) - th;
                            if (d >= 0)
                                continue;
                            var np = X[i] - nrm * d;
                            var disp = np - _xp[i] - mv;
                            var tang = disp - nrm * Vector3.Dot(disp, nrm);
                            X[i] = np - tang * fr;
                            if (_touchMark[i] == 0)
                            {
                                _touchMark[i] = 1;
                                _touchedNext[next++] = i;
                            }
                        }
                        break;
                    }
            }
        }
        _touchedCount = next;
    }

    /// <summary>Deepest penetration of a free particle into a collider now (0 = none), m — the gate's "no penetration" measure
    /// (the cloth's thickness is NOT counted: a particle exactly on the surface reads 0).</summary>
    public float MeasurePenetration()
    {
        var A = Asset;
        int n = A.ParticleCount;
        float worst = 0;
        for (int c = 0; c < _colCount; c++)
        {
            var col = _colCur[c];
            col.A -= Origin;
            col.B -= Origin;
            for (int i = 0; i < n; i++)
            {
                if (A.Pin[i] != 0 || (c < 64 && (_exclude[i] >> c & 1) != 0))
                    continue;
                float pen = Depth(col, X[i]);
                if (pen > worst)
                    worst = pen;
            }
        }
        return worst;
    }

    // ── self-collision: hashed grid, once per step; pairs that are close at rest are skipped ──
    private const int HashSize = 1024;
    private void SelfCollide()
    {
        var A = Asset;
        int n = A.ParticleCount;
        float d0 = MathF.Max(1e-3f, Params.SelfDistance), inv = 1f / d0;
        Array.Clear(_cellStart);
        for (int i = 0; i < n; i++)
        {
            var p = X[i] * inv;
            int h = Cell((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));
            _cellOf[i] = h;
            _cellStart[h + 1]++;
        }
        for (int c = 0; c < HashSize; c++)
            _cellStart[c + 1] += _cellStart[c];
        // counting sort (stable, deterministic)
        int[] cursor = _cursor;
        Array.Copy(_cellStart, cursor, HashSize);
        for (int i = 0; i < n; i++)
            _order[cursor[_cellOf[i]]++] = i;
        float dd = d0 * d0, restSkip = d0 * 1.5f, rs2 = restSkip * restSkip;
        for (int i = 0; i < n; i++)
        {
            var p = X[i] * inv;
            int cx = (int)MathF.Floor(p.X), cy = (int)MathF.Floor(p.Y), cz = (int)MathF.Floor(p.Z);
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            {
                int h = Cell(cx + dx, cy + dy, cz + dz);
                for (int k = _cellStart[h]; k < _cellStart[h + 1]; k++)
                {
                    int j = _order[k];
                    if (j <= i)
                        continue;
                    var d = X[j] - X[i];
                    float l2 = d.LengthSquared();
                    if (l2 >= dd || l2 < 1e-14f)
                        continue;
                    if (Vector3.DistanceSquared(A.Rest[i], A.Rest[j]) < rs2)
                        continue;
                    float wi = _invMass[i], wj = _invMass[j], ws = wi + wj;
                    if (ws <= 0)
                        continue;
                    float l = MathF.Sqrt(l2), corr = (d0 - l) / (l * ws);
                    X[i] -= d * (corr * wi);
                    X[j] += d * (corr * wj);
                }
            }
        }
    }
    private readonly int[] _cursor = new int[HashSize];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Cell(int x, int y, int z) => (int)(((uint)x * 73856093u ^ (uint)y * 19349663u ^ (uint)z * 83492791u) & (HashSize - 1));

    // ── GPU path (BdvEngine's ClothGpu keeps the particles on the GPU; this does the frame's bookkeeping on the CPU) ──
    /// <summary>What a GPU step needs this frame (see <see cref="PrepareGpu"/>).</summary>
    public struct GpuFrame
    {
        /// <summary>Applied to the stored particles before the substeps (relative positions × <see cref="PreTransform"/>;
        /// velocities by its linear part): the frame's inertia shift, a teleport carry or a frozen carry.</summary>
        public Matrix4x4 PreTransform;
        public int Substeps; public float H, Keep, AlphaStretch, AlphaShear, AlphaBend, InvDensity;
        public Vector3 FrameVelocity;
        /// <summary>False = carried only (frozen / far frame): no substeps.</summary>
        public bool Simulate;
    }
    /// <summary>The GPU twin of the frame setup in <see cref="Step"/>: origin follow, inertia shift or teleport / frozen carry,
    /// the substep count, pin targets at both frame ends (<see cref="PinStart"/>, <see cref="PinEnd"/>) and the colliders at both
    /// ends (<see cref="CollidersStart"/> / <see cref="CollidersEnd"/>, relative to the new origin). The particles themselves stay
    /// on the GPU (<see cref="X"/> is not advanced). <paramref name="carryOnly"/>: a frozen / skipped frame.</summary>
    public GpuFrame PrepareGpu(float dt, bool carryOnly, float rateScale = 1f)
    {
        var P = Params;
        var A = Asset;
        int n = A.ParticleCount;
        var f = new GpuFrame { PreTransform = Matrix4x4.Identity, Simulate = !carryOnly && dt > 0 };
        dt = MathF.Min(MathF.Max(dt, 0), 1f / 15f);
        var newOrigin = _anchorCur[0].Translation;
        var shift = newOrigin - Origin;
        float inertia = Math.Clamp(P.InertiaScale, 0, 1);
        bool teleport = shift.LengthSquared() > P.TeleportDistance * P.TeleportDistance;
        if (!_placed)
        {
            _placed = true;
            teleport = false;
        }
        Vector3 prevOff;
        if (teleport || carryOnly)
        {
            // rigid carry with the first anchor: x' = (Origin + x)·rel − newOrigin
            Matrix4x4.Invert(_anchorPrev[0], out var inv);
            var rel = inv * _anchorCur[0];
            var lin = rel;
            lin.M41 = lin.M42 = lin.M43 = 0;
            var t = Vector3.Transform(Origin, rel) - newOrigin;
            f.PreTransform = lin;
            f.PreTransform.M41 = t.X;
            f.PreTransform.M42 = t.Y;
            f.PreTransform.M43 = t.Z;
            for (int s = 0; s < _anchorPrev.Length; s++)
                _anchorPrev[s] = _anchorCur[s];
            Array.Copy(_colCur, _colPrev, _colCount);
            prevOff = newOrigin;
            inertia = 1;
            shift = Vector3.Zero;
            Stats.Teleported = teleport;
        }
        else
        {
            f.PreTransform = Matrix4x4.CreateTranslation(-shift * inertia);
            prevOff = Origin + shift * inertia;
        }
        Origin = newOrigin;
        f.FrameVelocity = dt > 0 ? shift * (1 - inertia) / dt : Vector3.Zero;
        int ns = !f.Simulate ? 0 : Math.Clamp((int)MathF.Ceiling(dt * P.SubstepHz * rateScale - 1e-4f), 1, Math.Max(1, P.MaxSubsteps));
        float h = ns > 0 ? dt / ns : 0;
        f.Substeps = ns;
        f.H = h;
        Stats.Substeps = ns;
        f.Keep = MathF.Exp(-MathF.Max(0, P.Damping) * h);
        float ih2 = h > 0 ? 1f / (h * h) : 0;
        f.AlphaStretch = P.StretchCompliance * ih2;
        f.AlphaShear = P.ShearCompliance * ih2;
        f.AlphaBend = P.BendCompliance * ih2;
        f.InvDensity = 1f / MathF.Max(1e-4f, P.AreaDensity * MathF.Max(0.05f, P.Weight));
        for (int i = 0; i < n; i++)
        {
            int pin = A.Pin[i];
            if (pin == 0)
                continue;
            _pinA[i] = Vector3.Transform(PinLocal[i], _anchorPrev[pin - 1]) - prevOff;
            _pinB[i] = Vector3.Transform(PinLocal[i], _anchorCur[pin - 1]) - newOrigin;
        }
        for (int c = 0; c < _colCount; c++)
        {
            _colSub[c] = _colPrev[c];
            _colSub[c].A -= prevOff;
            _colSub[c].B -= prevOff;
            _gpuColEnd[c] = _colCur[c];
            _gpuColEnd[c].A -= newOrigin;
            _gpuColEnd[c].B -= newOrigin;
        }
        for (int s = 0; s < _anchorPrev.Length; s++)
            _anchorPrev[s] = _anchorCur[s];
        Array.Copy(_colCur, _colPrev, _colCount);
        _colPrevCount = _colCount;
        return f;
    }
    private ClothCollider[] _gpuColEnd = new ClothCollider[16];
    public ReadOnlySpan<Vector3> PinStart => _pinA;
    public ReadOnlySpan<Vector3> PinEnd => _pinB;
    public ReadOnlySpan<ClothCollider> CollidersStart => _colSub.AsSpan(0, _colCount);
    public ReadOnlySpan<ClothCollider> CollidersEnd => _gpuColEnd.AsSpan(0, _colCount);
    /// <summary>The rest placement (relative to <see cref="Origin"/>) a GPU cloth starts from: <see cref="X"/> after placing,
    /// without settling (the GPU settles it in its first frames).</summary>
    public void PlaceAtRest()
    {
        Origin = _anchorCur[0].Translation;
        for (int s = 0; s < _anchorPrev.Length; s++)
            _anchorPrev[s] = _anchorCur[s];
        Array.Copy(_colCur, _colPrev, _colCount);
        for (int i = 0; i < X.Length; i++)
        {
            X[i] = Vector3.Transform(PinLocal[i], _anchorCur[SlotOf(i)]) - Origin;
            V[i] = Vector3.Zero;
        }
        _placed = true;
        _frozen = false;
        _sleeping = false;
        ComputeRestOverlaps();
    }

    // ── output ──
    /// <summary>Area-weighted particle normals of the current pose into <see cref="Normals"/>.</summary>
    public void ComputeNormals()
    {
        var T = Asset.Tris;
        int n = Asset.ParticleCount;
        for (int i = 0; i < n; i++)
            _n[i] = Vector3.Zero;
        for (int t = 0; t + 2 < T.Length; t += 3)
        {
            int a = T[t], b = T[t + 1], c = T[t + 2];
            var cr = Vector3.Cross(X[b] - X[a], X[c] - X[a]);
            _n[a] += cr;
            _n[b] += cr;
            _n[c] += cr;
        }
        for (int i = 0; i < n; i++)
        {
            float l = _n[i].Length();
            _n[i] = l > 1e-12f ? _n[i] / l : Vector3.UnitY;
        }
    }
    public ReadOnlySpan<Vector3> Normals => _n;

    /// <summary>Write positions and normals of every render vertex into <paramref name="verts"/> (<paramref name="stride"/>
    /// floats per vertex, position at 0, normal at <paramref name="normalOffset"/>), transformed by
    /// <paramref name="simToLocal"/> (sim-relative → the render node's local space: translate(<see cref="Origin"/>) ·
    /// inverse(node world)). Computes the normals. Returns the local bounds.</summary>
    public (Vector3 Min, Vector3 Max) WriteVertices(Span<float> verts, int stride, int normalOffset, in Matrix4x4 simToLocal, bool flipNormals = false)
    {
        ComputeNormals();
        var map = Asset.RenderMap;
        int rv = Asset.RenderVertexCount;
        var mn = new Vector3(float.MaxValue);
        var mx = new Vector3(float.MinValue);
        bool ident = simToLocal.IsIdentity;
        float sgn = flipNormals ? -1 : 1;
        for (int v = 0; v < rv; v++)
        {
            int p = map == null ? v : map[v];
            var pos = ident ? X[p] : Vector3.Transform(X[p], simToLocal);
            var nr = ident ? _n[p] : Vector3.Normalize(Vector3.TransformNormal(_n[p], simToLocal));
            int o = v * stride;
            verts[o] = pos.X;
            verts[o + 1] = pos.Y;
            verts[o + 2] = pos.Z;
            verts[o + normalOffset] = nr.X * sgn;
            verts[o + normalOffset + 1] = nr.Y * sgn;
            verts[o + normalOffset + 2] = nr.Z * sgn;
            mn = Vector3.Min(mn, pos);
            mx = Vector3.Max(mx, pos);
        }
        return (mn, mx);
    }

    /// <summary>World position of particle <paramref name="i"/>.</summary>
    public Vector3 WorldPosition(int i) => Origin + X[i];

    /// <summary>World-space bounds of the cloth now.</summary>
    public (Vector3 Min, Vector3 Max) WorldBounds()
    {
        var mn = new Vector3(float.MaxValue);
        var mx = new Vector3(float.MinValue);
        for (int i = 0; i < X.Length; i++)
        {
            mn = Vector3.Min(mn, X[i]);
            mx = Vector3.Max(mx, X[i]);
        }
        return (mn + Origin, mx + Origin);
    }
}

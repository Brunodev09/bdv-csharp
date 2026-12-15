// [malleus-physics] 3D rigid-body dynamics: the solver's bodies and the contact constraints (soft step).
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine.Dynamics;

/// <summary>A body as the solver sees it during one step (index 0 = the static world: no mass, never moves).</summary>
internal struct SolverBody
{
    public Vector3 V, W;
    /// <summary>Centre of mass at the start of the step and now; rotation at the start and now.</summary>
    public Vector3 X0, X; public Quaternion Q0, Q;
    public float InvMass; public Mat3 InvI;
    public float LinDamp, AngDamp, GravityScale;
    public Vector3 Force, Torque;
    public int Body;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly Quaternion DQ() => Q * Quaternion.Conjugate(Q0);
}

internal struct ContactPointC
{
    public Vector3 RA, RB;            // world anchors from each COM at the start of the step (fixed for the Jacobians)
    public Vector3 LocalA, LocalB;    // the same in the bodies' frames (matching across steps)
    public float BaseSep;             // separation − (rB − rA)·n: the current separation is d·n + BaseSep
    public float NormalMass, T1Mass, T2Mass;
    public float K11, K12, K22;       // [malleus-physics] the friction's 2×2 effective-mass block (the two tangents are coupled through rotation)
    public float Pn, Pt1, Pt2, MaxPn;
    public float RelVel;              // normal velocity at the start (restitution, impact sounds)
    public int Id;                    // [malleus-physics] the narrowphase's feature id (warm starting matches it)
}
[InlineArray(4)]
internal struct CPoints4
{
    private ContactPointC _p;
}

/// <summary>A contact manifold as a constraint: bodies (solver indices, 0 = static), normal A → B, up to 4 points.</summary>
internal struct ContactC
{
    public int A, B;                  // solver indices
    public int BodyA, BodyB;          // world body slots (−1 = static world)
    public long Key;                  // (bodyA, bodyB | static key) for warm starting
    public Vector3 N, T1, T2;
    public float Friction, Restitution;
    public int Count;
    public CPoints4 P;
    public bool Stiff;                // against static / kinematic: the stiffer softness
    public int StaticUser;            // the static piece's user tag (sounds)
    public int Island;
}

internal static class ContactSolver
{
    public const float MaxBiasVelocity = 3f;     // m/s: overlap is pushed out no faster than this (no explosions)
    public const float RestitutionThreshold = 1f;

    public static void Prepare(ref ContactC c, SolverBody[] sb)
    {
        ref var a = ref sb[c.A];
        ref var b = ref sb[c.B];
        float mA = a.InvMass, mB = b.InvMass;
        var n = c.N;
        for (int k = 0; k < c.Count; k++)
        {
            ref var p = ref c.P[k];
            var rnA = Vector3.Cross(p.RA, n);
            var rnB = Vector3.Cross(p.RB, n);
            float kn = mA + mB + Vector3.Dot(rnA, a.InvI * rnA) + Vector3.Dot(rnB, b.InvI * rnB);
            p.NormalMass = kn > 0 ? 1 / kn : 0;
            var r1A = Vector3.Cross(p.RA, c.T1);
            var r1B = Vector3.Cross(p.RB, c.T1);
            float k1 = mA + mB + Vector3.Dot(r1A, a.InvI * r1A) + Vector3.Dot(r1B, b.InvI * r1B);
            p.T1Mass = k1 > 0 ? 1 / k1 : 0;
            var r2A = Vector3.Cross(p.RA, c.T2);
            var r2B = Vector3.Cross(p.RB, c.T2);
            float k2 = mA + mB + Vector3.Dot(r2A, a.InvI * r2A) + Vector3.Dot(r2B, b.InvI * r2B);
            p.T2Mass = k2 > 0 ? 1 / k2 : 0;
            p.K11 = k1;
            p.K22 = k2;
            p.K12 = Vector3.Dot(r1A, a.InvI * r2A) + Vector3.Dot(r1B, b.InvI * r2B);
            var dv = b.V + Vector3.Cross(b.W, p.RB) - a.V - Vector3.Cross(a.W, p.RA);
            p.RelVel = Vector3.Dot(dv, n);
            p.MaxPn = 0;
        }
    }

    public static void WarmStart(ref ContactC c, SolverBody[] sb)
    {
        ref var a = ref sb[c.A];
        ref var b = ref sb[c.B];
        for (int k = 0; k < c.Count; k++)
        {
            ref var p = ref c.P[k];
            var P = c.N * p.Pn + c.T1 * p.Pt1 + c.T2 * p.Pt2;
            a.V -= P * a.InvMass;
            a.W -= a.InvI * Vector3.Cross(p.RA, P);
            b.V += P * b.InvMass;
            b.W += b.InvI * Vector3.Cross(p.RB, P);
        }
    }

    public static void Solve(ref ContactC c, SolverBody[] sb, float invH, in Softness soft, bool useBias)
    {
        ref var a = ref sb[c.A];
        ref var b = ref sb[c.B];
        float mA = a.InvMass, mB = b.InvMass;
        var dqA = a.DQ();
        var dqB = b.DQ();
        var dp = (b.X - b.X0) - (a.X - a.X0);
        var n = c.N;
        float total = 0;
        for (int k = 0; k < c.Count; k++)
        {
            ref var p = ref c.P[k];
            var d = dp + Vector3.Transform(p.RB, dqB) - Vector3.Transform(p.RA, dqA);
            float s = Vector3.Dot(d, n) + p.BaseSep;
            float bias = 0, massScale = 1, impulseScale = 0;
            if (s > 0)
                bias = s * invH;   // speculative: may close the gap this substep, no more
            else if (useBias)
            {
                bias = MathF.Max(soft.BiasRate * s, -MaxBiasVelocity);
                massScale = soft.MassScale;
                impulseScale = soft.ImpulseScale;
            }
            var dv = b.V + Vector3.Cross(b.W, p.RB) - a.V - Vector3.Cross(a.W, p.RA);
            float vn = Vector3.Dot(dv, n);
            float imp = -p.NormalMass * massScale * (vn + bias) - impulseScale * p.Pn;
            float np = MathF.Max(p.Pn + imp, 0);
            imp = np - p.Pn;
            p.Pn = np;
            p.MaxPn = MathF.Max(p.MaxPn, imp);
            total += np;
            var P = n * imp;
            a.V -= P * mA;
            a.W -= a.InvI * Vector3.Cross(p.RA, P);
            b.V += P * mB;
            b.W += b.InvI * Vector3.Cross(p.RB, P);
        }
        // friction (isotropic: the tangent impulse is clamped to a disc). [malleus-physics] Both tangents at once, through their
        // 2×2 block: through rotation they are coupled (a thin limb's contact off its axis: strongly), and two separate rows
        // solved from the same velocity overshoot each other and feed a spin until the part flies off (a goose's shin)
        for (int k = 0; k < c.Count; k++)
        {
            ref var p = ref c.P[k];
            var dv = b.V + Vector3.Cross(b.W, p.RB) - a.V - Vector3.Cross(a.W, p.RA);
            float v1 = Vector3.Dot(dv, c.T1), v2 = Vector3.Dot(dv, c.T2), i1, i2;
            float det = p.K11 * p.K22 - p.K12 * p.K12;
            if (det > 1e-12f * MathF.Max(1, p.K11 * p.K22))
            {
                float id = 1 / det;
                i1 = -(p.K22 * v1 - p.K12 * v2) * id;
                i2 = -(p.K11 * v2 - p.K12 * v1) * id;
            }
            else
            {
                i1 = -p.T1Mass * v1;
                i2 = -p.T2Mass * v2;
            }
            float n1 = p.Pt1 + i1, n2 = p.Pt2 + i2;
            float max = c.Friction * p.Pn;
            float l2 = n1 * n1 + n2 * n2;
            if (l2 > max * max)
            {
                float k2 = max / MathF.Sqrt(l2);
                n1 *= k2;
                n2 *= k2;
            }
            i1 = n1 - p.Pt1;
            i2 = n2 - p.Pt2;
            p.Pt1 = n1;
            p.Pt2 = n2;
            var P = c.T1 * i1 + c.T2 * i2;
            a.V -= P * mA;
            a.W -= a.InvI * Vector3.Cross(p.RA, P);
            b.V += P * mB;
            b.W += b.InvI * Vector3.Cross(p.RB, P);
        }
    }

    public static void Restitution(ref ContactC c, SolverBody[] sb)
    {
        if (c.Restitution <= 0)
            return;
        ref var a = ref sb[c.A];
        ref var b = ref sb[c.B];
        for (int k = 0; k < c.Count; k++)
        {
            ref var p = ref c.P[k];
            if (p.RelVel > -RestitutionThreshold || p.MaxPn == 0)
                continue;
            var dv = b.V + Vector3.Cross(b.W, p.RB) - a.V - Vector3.Cross(a.W, p.RA);
            float vn = Vector3.Dot(dv, c.N);
            float imp = -p.NormalMass * (vn + c.Restitution * p.RelVel);
            float np = MathF.Max(p.Pn + imp, 0);
            imp = np - p.Pn;
            p.Pn = np;
            p.MaxPn = MathF.Max(p.MaxPn, imp);
            var P = c.N * imp;
            a.V -= P * a.InvMass;
            a.W -= a.InvI * Vector3.Cross(p.RA, P);
            b.V += P * b.InvMass;
            b.W += b.InvI * Vector3.Cross(p.RB, P);
        }
    }
}

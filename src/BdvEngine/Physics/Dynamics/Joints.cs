// [malleus-physics] 3D rigid-body dynamics: joints (ball-socket with swing-cone and twist limits, hinge with limits and a
// motor, fixed, distance / rope, grab), angular drives (powered ragdolls) and joint friction. Soft-step formulation: the
// hard parts are stiff springs (twice the contact frequency) solved every substep against the CURRENT body poses, with a
// relax pass without bias; drives, motors, grab springs and friction are solved in both passes.
using System.Numerics;

namespace BdvEngine.Dynamics;

public enum JointKind : byte
{
    Ball, Hinge, Fixed, Distance, Grab
}

public readonly record struct JointId(int Index, int Gen)
{
    public static readonly JointId None = new(-1, 0);
    public bool IsNone => Index < 0;
}

/// <summary>What a joint connects and how. Anchors and frames are in each body's FRAME (origin based, like
/// <see cref="BodyDesc.Position"/>); a missing body (B = None) is the world: its anchor is a world point. The joint frame's
/// X axis is the twist axis (ball) or the hinge axis; Y and Z span the swing plane.</summary>
public struct JointDesc
{
    public JointKind Kind;
    public BodyId A, B;
    public Vector3 AnchorA, AnchorB;
    public Quaternion FrameA, FrameB;
    public bool CollideConnected;
    /// <summary>Ball: elliptical swing cone (half angles about the frame's Y and Z, radians) and the twist range about X.</summary>
    public bool SwingLimit, TwistLimit;
    public float SwingY, SwingZ, TwistMin, TwistMax;
    /// <summary>Hinge: angle range about X (radians) and a velocity motor.</summary>
    public bool Limit, Motor;
    public float Lower, Upper, MotorSpeed, MotorMaxTorque;
    /// <summary>Angular drive towards a target rotation of frame B relative to frame A (powered ragdolls).</summary>
    public bool Drive;
    public Quaternion DriveTarget;
    public float DriveHertz, DriveDamping, DriveMaxTorque;
    /// <summary>Resisting torque (N·m) at the joint: dead limbs settle instead of swinging forever.</summary>
    public float FrictionTorque;
    /// <summary>Distance: lengths (MaxLength &gt; 0 makes a rope; MinLength &gt; 0 a strut).</summary>
    public float MinLength, MaxLength;
    /// <summary>Grab: a soft pull of the anchor on B towards <see cref="Target"/> (a world point).</summary>
    public Vector3 Target;
    public float GrabHertz, GrabDamping, GrabMaxForce;
    public static JointDesc Ball(BodyId a, BodyId b, Vector3 anchorA, Vector3 anchorB) => new() { Kind = JointKind.Ball, A = a, B = b, AnchorA = anchorA, AnchorB = anchorB, FrameA = Quaternion.Identity, FrameB = Quaternion.Identity, DriveTarget = Quaternion.Identity };
    public static JointDesc Hinge(BodyId a, BodyId b, Vector3 anchorA, Vector3 anchorB, Quaternion frameA, Quaternion frameB) => new() { Kind = JointKind.Hinge, A = a, B = b, AnchorA = anchorA, AnchorB = anchorB, FrameA = frameA, FrameB = frameB, DriveTarget = Quaternion.Identity };
    public static JointDesc Rope(BodyId a, BodyId b, Vector3 anchorA, Vector3 anchorB, float length) => new() { Kind = JointKind.Distance, A = a, B = b, AnchorA = anchorA, AnchorB = anchorB, MaxLength = length, FrameA = Quaternion.Identity, FrameB = Quaternion.Identity, DriveTarget = Quaternion.Identity };
    public static JointDesc Grab(BodyId b, Vector3 anchorB, Vector3 target, float hertz = 3, float damping = 0.9f, float maxForce = 2000) => new() { Kind = JointKind.Grab, A = BodyId.None, B = b, AnchorB = anchorB, Target = target, GrabHertz = hertz, GrabDamping = damping, GrabMaxForce = maxForce, FrameA = Quaternion.Identity, FrameB = Quaternion.Identity, DriveTarget = Quaternion.Identity };
}

/// <summary>A joint in the world's slot array (<c>ref var j = ref world.Joint(id)</c>): change limits, drives and the
/// grab target live.</summary>
public struct Joint
{
    public JointKind Kind;
    public bool Alive; public int Gen;
    public int BodyA, BodyB;              // slots, −1 = world
    public Vector3 LocalA, LocalB;        // anchors from each COM, in the body frames (world point for the world side)
    public Quaternion FrameA, FrameB;
    public bool CollideConnected;
    public bool SwingLimit, TwistLimit; public float SwingY, SwingZ, TwistMin, TwistMax;
    public bool Limit, Motor; public float Lower, Upper, MotorSpeed, MotorMaxTorque;
    public bool Drive; public Quaternion DriveTarget; public float DriveHertz, DriveDamping, DriveMaxTorque;
    public float FrictionTorque;
    public float MinLength, MaxLength;
    public Vector3 Target; public float GrabHertz, GrabDamping, GrabMaxForce;
    /// <summary>The last step's constraint force magnitude (N) at the anchor (a rope's tension, a grab's pull).</summary>
    public float Force;
    // solver state
    internal int SA, SB, Island;
    internal Vector3 LinImp, AngImp, DriveImp, FricImp;
    internal float SwingImp, TwLoImp, TwHiImp, LoImp, HiImp, MotorImp, MinImp, MaxImp;
    internal float AlignImp1, AlignImp2;
}

internal static class JointSolver
{
    private const float MaxLinBias = 8f, MaxAngBias = 12f;

    public static void WarmStart(ref Joint j, SolverBody[] sb)
    {
        ref var a = ref sb[j.SA];
        ref var b = ref sb[j.SB];
        var rA = Vector3.Transform(j.LocalA, a.Q);
        var rB = Vector3.Transform(j.LocalB, b.Q);
        if (!j.Drive)
            j.DriveImp = Vector3.Zero;
        var lin = j.LinImp;
        var ang = (j.Kind == JointKind.Fixed ? j.AngImp : Vector3.Zero) + j.DriveImp + j.FricImp;
        if (j.Kind == JointKind.Hinge)
        {
            var qa = a.Q * j.FrameA;
            var qb = b.Q * j.FrameB;
            var ax = Vector3.Transform(Vector3.UnitX, qa);
            ang += ax * (j.LoImp - j.HiImp + j.MotorImp);
            // [malleus-physics] the two align rows from their own accumulators along TODAY's axes (as the limits and the
            // motor): a world vector summed over the steps turned with the bodies, and its share along the hinge axis — which
            // these rows never take back — was a torque on the free axis every substep (a goose's knee spun up and blew apart)
            ang += Vector3.Cross(Vector3.Transform(Vector3.UnitY, qb), ax) * j.AlignImp1 + Vector3.Cross(Vector3.Transform(Vector3.UnitZ, qb), ax) * j.AlignImp2;
        }
        if (j.Kind == JointKind.Ball && (j.SwingLimit || j.TwistLimit))
        {
            LimitAxes(ref j, a.Q, b.Q, out var tw, out var sw);
            ang += tw * (j.TwLoImp - j.TwHiImp) - sw * j.SwingImp;
        }
        if (j.Kind == JointKind.Distance)
        {
            var d = b.X + rB - a.X - rA;
            float l = d.Length();
            if (l > 1e-6f)
                lin += d / l * (j.MinImp - j.MaxImp);
        }
        a.V -= lin * a.InvMass;
        a.W -= a.InvI * (Vector3.Cross(rA, lin) + ang);
        b.V += lin * b.InvMass;
        b.W += b.InvI * (Vector3.Cross(rB, lin) + ang);
    }

    public static void Solve(ref Joint j, SolverBody[] sb, float h, float invH, in Softness hard, bool useBias)
    {
        ref var a = ref sb[j.SA];
        ref var b = ref sb[j.SB];
        switch (j.Kind)
        {
            case JointKind.Ball:
                Friction(ref j, ref a, ref b, h);
                if (j.Drive)
                    Drive(ref j, ref a, ref b, h);
                if (j.SwingLimit || j.TwistLimit)
                    SwingTwist(ref j, ref a, ref b, invH, hard, useBias);
                Point(ref j, ref a, ref b, hard, useBias);
                break;
            case JointKind.Hinge:
                Friction(ref j, ref a, ref b, h);
                HingeAxial(ref j, ref a, ref b, h, invH, hard, useBias);
                Align(ref j, ref a, ref b, hard, useBias);
                Point(ref j, ref a, ref b, hard, useBias);
                break;
            case JointKind.Fixed:
                FixedAngular(ref j, ref a, ref b, hard, useBias);
                Point(ref j, ref a, ref b, hard, useBias);
                break;
            case JointKind.Distance:
                Distance(ref j, ref a, ref b, invH, hard, useBias);
                break;
            case JointKind.Grab:
                Grab(ref j, ref b, h);
                break;
        }
    }

    /// <summary>Position projection (non-linear Gauss-Seidel) of the anchor points after the substeps: the soft joints'
    /// residual stretch under violent loads (a ragdoll hitting stairs) is removed without touching the velocities.</summary>
    public static void Project(ref Joint j, SolverBody[] sb)
    {
        if (j.Kind is not (JointKind.Ball or JointKind.Hinge or JointKind.Fixed))
            return;
        ref var a = ref sb[j.SA];
        ref var b = ref sb[j.SB];
        var rA = Vector3.Transform(j.LocalA, a.Q);
        var rB = Vector3.Transform(j.LocalB, b.Q);
        var C = b.X + rB - a.X - rA;
        if (C.LengthSquared() < 1e-8f)
            return;
        // [malleus-physics] a bounded step (as Box2D's NGS: at most MaxProjection of the gap and MaxProjectionTurn of rotation
        // per pass): the linearised turn of a light part far from its anchor (a bird's shin started in a folded pose) would
        // otherwise overshoot, and the passes feed on each other until the bodies fly apart
        float cl = C.Length();
        if (cl > MaxProjection)
            C *= MaxProjection / cl;
        var sA = Mat3.Skew(rA);
        var sB = Mat3.Skew(rB);
        var K = Mat3.Diagonal(a.InvMass + b.InvMass) + sA * a.InvI * sA.Transpose() + sB * b.InvI * sB.Transpose();
        var l = -K.Solve(C);
        var dA = a.InvMass > 0 ? -(a.InvI * Vector3.Cross(rA, l)) : Vector3.Zero;
        var dB = b.InvMass > 0 ? b.InvI * Vector3.Cross(rB, l) : Vector3.Zero;
        float turn = MathF.Max(dA.Length(), dB.Length());
        if (!(turn <= MaxProjectionTurn))
        {
            float k = float.IsFinite(turn) ? MaxProjectionTurn / turn : 0;
            l *= k;
            dA *= k;
            dB *= k;
        }
        if (a.InvMass > 0)
        {
            a.X -= l * a.InvMass;
            a.Q = QMath.Integrate(a.Q, dA, 1);
        }
        if (b.InvMass > 0)
        {
            b.X += l * b.InvMass;
            b.Q = QMath.Integrate(b.Q, dB, 1);
        }
    }
    /// <summary>[malleus-physics] Position projection's step bounds: gap (m) and turn (rad) per pass.</summary>
    public const float MaxProjection = 0.2f, MaxProjectionTurn = 0.15f;

    /// <summary>The current twist axis and swing axis of a ball joint (warm starting its limit rows).</summary>
    private static void LimitAxes(ref Joint j, Quaternion qA, Quaternion qB, out Vector3 twist, out Vector3 swing)
    {
        var qa = qA * j.FrameA;
        var qb = qB * j.FrameB;
        twist = Vector3.Transform(Vector3.UnitX, qa) + Vector3.Transform(Vector3.UnitX, qb);
        float l = twist.Length();
        twist = l > 1e-6f ? twist / l : Vector3.Zero;
        var rel = Quaternion.Conjugate(qa) * qb;
        if (rel.W < 0)
            rel = new Quaternion(-rel.X, -rel.Y, -rel.Z, -rel.W);
        float tl = MathF.Sqrt(rel.X * rel.X + rel.W * rel.W);
        var qt = tl > 1e-6f ? new Quaternion(rel.X / tl, 0, 0, rel.W / tl) : Quaternion.Identity;
        var qs = rel * Quaternion.Conjugate(qt);
        float sl = MathF.Sqrt(qs.Y * qs.Y + qs.Z * qs.Z);
        swing = sl > 1e-6f ? Vector3.Transform(new Vector3(0, qs.Y / sl, qs.Z / sl), qa) * (qs.W < 0 ? -1 : 1) : Vector3.Zero;
    }

    // ── the anchor points coincide (3 rows) ──
    private static void Point(ref Joint j, ref SolverBody a, ref SolverBody b, in Softness soft, bool useBias)
    {
        var rA = Vector3.Transform(j.LocalA, a.Q);
        var rB = Vector3.Transform(j.LocalB, b.Q);
        var C = b.X + rB - a.X - rA;
        var sA = Mat3.Skew(rA);
        var sB = Mat3.Skew(rB);
        var K = Mat3.Diagonal(a.InvMass + b.InvMass) + sA * a.InvI * sA.Transpose() + sB * b.InvI * sB.Transpose();
        var cdot = b.V + Vector3.Cross(b.W, rB) - a.V - Vector3.Cross(a.W, rA);
        Vector3 bias = Vector3.Zero;
        float ms = 1, isc = 0;
        if (useBias)
        {
            bias = C * soft.BiasRate;
            float bl = bias.Length();
            if (bl > MaxLinBias)
                bias *= MaxLinBias / bl;
            ms = soft.MassScale;
            isc = soft.ImpulseScale;
        }
        var imp = -K.Solve(cdot + bias) * ms - j.LinImp * isc;
        j.LinImp += imp;
        a.V -= imp * a.InvMass;
        a.W -= a.InvI * Vector3.Cross(rA, imp);
        b.V += imp * b.InvMass;
        b.W += b.InvI * Vector3.Cross(rB, imp);
    }

    // ── one unilateral angular row: s ≥ 0, ds/dt = (wB − wA)·u ──
    private static void AngRow(ref SolverBody a, ref SolverBody b, Vector3 u, float s, ref float acc, float invH, in Softness soft, bool useBias)
    {
        float k = Vector3.Dot(u, a.InvI * u) + Vector3.Dot(u, b.InvI * u);
        if (k <= 1e-12f)
            return;
        float m = 1 / k, vn = Vector3.Dot(b.W - a.W, u);
        float bias = 0, ms = 1, isc = 0;
        if (s > 0)
            bias = s * invH;
        else if (useBias)
        {
            bias = MathF.Max(soft.BiasRate * s, -MaxAngBias);
            ms = soft.MassScale;
            isc = soft.ImpulseScale;
        }
        float imp = -m * ms * (vn + bias) - isc * acc;
        float na = MathF.Max(acc + imp, 0);
        imp = na - acc;
        acc = na;
        var L = u * imp;
        a.W -= a.InvI * L;
        b.W += b.InvI * L;
    }

    // ── ball: swing cone (elliptical) + twist range, from the swing–twist split of frame B relative to frame A ──
    private static void SwingTwist(ref Joint j, ref SolverBody a, ref SolverBody b, float invH, in Softness soft, bool useBias)
    {
        var qa = a.Q * j.FrameA;
        var qb = b.Q * j.FrameB;
        var rel = Quaternion.Conjugate(qa) * qb;
        if (rel.W < 0)
            rel = new Quaternion(-rel.X, -rel.Y, -rel.Z, -rel.W);
        float tl = MathF.Sqrt(rel.X * rel.X + rel.W * rel.W);
        var qt = tl > 1e-6f ? new Quaternion(rel.X / tl, 0, 0, rel.W / tl) : Quaternion.Identity;
        var qs = rel * Quaternion.Conjugate(qt);
        if (j.TwistLimit)
        {
            float tw = QMath.Wrap(2 * MathF.Atan2(qt.X, qt.W));
            var ax = Vector3.Transform(Vector3.UnitX, qa) + Vector3.Transform(Vector3.UnitX, qb);
            float axl = ax.Length();
            if (axl > 1e-6f)
            {
                ax /= axl;
                AngRow(ref a, ref b, ax, tw - j.TwistMin, ref j.TwLoImp, invH, soft, useBias);
                AngRow(ref a, ref b, -ax, j.TwistMax - tw, ref j.TwHiImp, invH, soft, useBias);
            }
        }
        if (j.SwingLimit)
        {
            float sy = qs.Y, sz = qs.Z, sw = MathF.Abs(qs.W);
            float sl = MathF.Sqrt(sy * sy + sz * sz);
            if (sl > 1e-6f)
            {
                float phi = 2 * MathF.Atan2(sl, sw);
                float ay = sy / sl, az = sz / sl;
                float ly = MathF.Max(j.SwingY, 1e-3f), lz = MathF.Max(j.SwingZ, 1e-3f);
                float lim = 1 / MathF.Sqrt(ay * ay / (ly * ly) + az * az / (lz * lz));
                var axis = Vector3.Transform(new Vector3(0, ay, az), qa);
                if (qs.W < 0)
                    axis = -axis;
                AngRow(ref a, ref b, -axis, lim - phi, ref j.SwingImp, invH, soft, useBias);
            }
        }
    }

    // ── hinge: the two axes stay parallel (2 rows) ──
    private static void Align(ref Joint j, ref SolverBody a, ref SolverBody b, in Softness soft, bool useBias)
    {
        var qa = a.Q * j.FrameA;
        var qb = b.Q * j.FrameB;
        var a1 = Vector3.Transform(Vector3.UnitX, qa);
        var b2 = Vector3.Transform(Vector3.UnitY, qb);
        var c2 = Vector3.Transform(Vector3.UnitZ, qb);
        var u1 = Vector3.Cross(b2, a1);
        var u2 = Vector3.Cross(c2, a1);
        float C1 = Vector3.Dot(a1, b2), C2 = Vector3.Dot(a1, c2);
        var IA = a.InvI;
        var IB = b.InvI;
        float k11 = Vector3.Dot(u1, IA * u1) + Vector3.Dot(u1, IB * u1), k12 = Vector3.Dot(u1, IA * u2) + Vector3.Dot(u1, IB * u2), k22 = Vector3.Dot(u2, IA * u2) + Vector3.Dot(u2, IB * u2);
        float det = k11 * k22 - k12 * k12;
        if (MathF.Abs(det) < 1e-12f)
            return;
        var dw = b.W - a.W;
        float v1 = Vector3.Dot(u1, dw), v2 = Vector3.Dot(u2, dw);
        float b1 = 0, b2b = 0, ms = 1, isc = 0;
        if (useBias)
        {
            b1 = Math.Clamp(C1 * soft.BiasRate, -MaxAngBias, MaxAngBias);
            b2b = Math.Clamp(C2 * soft.BiasRate, -MaxAngBias, MaxAngBias);
            ms = soft.MassScale;
            isc = soft.ImpulseScale;
        }
        float r1 = v1 + b1, r2 = v2 + b2b, id = 1 / det;
        float l1 = -(k22 * r1 - k12 * r2) * id * ms - isc * j.AlignImp1;
        float l2 = -(-k12 * r1 + k11 * r2) * id * ms - isc * j.AlignImp2;
        j.AlignImp1 += l1;
        j.AlignImp2 += l2;
        var L = u1 * l1 + u2 * l2;
        a.W -= IA * L;
        b.W += IB * L;
    }

    // ── hinge: angle limits and the motor ──
    private static void HingeAxial(ref Joint j, ref SolverBody a, ref SolverBody b, float h, float invH, in Softness soft, bool useBias)
    {
        var qa = a.Q * j.FrameA;
        var qb = b.Q * j.FrameB;
        var ax = Vector3.Transform(Vector3.UnitX, qa);
        if (j.Motor)
        {
            float k = Vector3.Dot(ax, a.InvI * ax) + Vector3.Dot(ax, b.InvI * ax);
            if (k > 1e-12f)
            {
                float cd = Vector3.Dot(b.W - a.W, ax) - j.MotorSpeed;
                float imp = -cd / k, max = j.MotorMaxTorque * h, old = j.MotorImp;
                j.MotorImp = Math.Clamp(old + imp, -max, max);
                imp = j.MotorImp - old;
                a.W -= a.InvI * (ax * imp);
                b.W += b.InvI * (ax * imp);
            }
        }
        if (j.Limit)
        {
            var yA = Vector3.Transform(Vector3.UnitY, qa);
            var zA = Vector3.Transform(Vector3.UnitZ, qa);
            var yB = Vector3.Transform(Vector3.UnitY, qb);
            float ang = MathF.Atan2(Vector3.Dot(yB, zA), Vector3.Dot(yB, yA));
            AngRow(ref a, ref b, ax, ang - j.Lower, ref j.LoImp, invH, soft, useBias);
            AngRow(ref a, ref b, -ax, j.Upper - ang, ref j.HiImp, invH, soft, useBias);
        }
    }

    // ── fixed: no relative rotation ──
    private static void FixedAngular(ref Joint j, ref SolverBody a, ref SolverBody b, in Softness soft, bool useBias)
    {
        var qa = a.Q * j.FrameA;
        var qb = b.Q * j.FrameB;
        var err = QMath.ToRotationVector((qa * j.DriveTarget) * Quaternion.Conjugate(qb));
        var K = a.InvI + b.InvI;
        var cdot = b.W - a.W;
        Vector3 bias = Vector3.Zero;
        float ms = 1, isc = 0;
        if (useBias)
        {
            bias = -err * soft.BiasRate;
            ms = soft.MassScale;
            isc = soft.ImpulseScale;
        }
        var imp = -K.Solve(cdot + bias) * ms - j.AngImp * isc;
        j.AngImp += imp;
        a.W -= a.InvI * imp;
        b.W += b.InvI * imp;
    }

    // ── drive: a damped angular spring towards DriveTarget (both passes) ──
    private static void Drive(ref Joint j, ref SolverBody a, ref SolverBody b, float h)
    {
        if (j.DriveHertz <= 0)
            return;
        var soft = Softness.Make(j.DriveHertz, j.DriveDamping, h);
        var qa = a.Q * j.FrameA;
        var qb = b.Q * j.FrameB;
        var err = QMath.ToRotationVector((qa * j.DriveTarget) * Quaternion.Conjugate(qb));
        var K = a.InvI + b.InvI;
        var cdot = b.W - a.W;
        var imp = -K.Solve(cdot - err * soft.BiasRate) * soft.MassScale - j.DriveImp * soft.ImpulseScale;
        var old = j.DriveImp;
        var na = old + imp;
        float max = j.DriveMaxTorque * h;
        float nl = na.Length();
        if (max > 0 && nl > max)
            na *= max / nl;
        imp = na - old;
        j.DriveImp = na;
        a.W -= a.InvI * imp;
        b.W += b.InvI * imp;
    }

    // ── friction: a capped torque against relative spin (both passes) ──
    private static void Friction(ref Joint j, ref SolverBody a, ref SolverBody b, float h)
    {
        if (j.FrictionTorque <= 0)
            return;
        var K = a.InvI + b.InvI;
        var imp = -K.Solve(b.W - a.W);
        var old = j.FricImp;
        var na = old + imp;
        float max = j.FrictionTorque * h;
        float nl = na.Length();
        if (nl > max)
            na *= max / nl;
        imp = na - old;
        j.FricImp = na;
        a.W -= a.InvI * imp;
        b.W += b.InvI * imp;
    }

    // ── distance: rope (max) and strut (min) ──
    private static void Distance(ref Joint j, ref SolverBody a, ref SolverBody b, float invH, in Softness soft, bool useBias)
    {
        var rA = Vector3.Transform(j.LocalA, a.Q);
        var rB = Vector3.Transform(j.LocalB, b.Q);
        var d = b.X + rB - a.X - rA;
        float L = d.Length();
        if (L < 1e-6f)
            return;
        var n = d / L;
        var rnA = Vector3.Cross(rA, n);
        var rnB = Vector3.Cross(rB, n);
        float k = a.InvMass + b.InvMass + Vector3.Dot(rnA, a.InvI * rnA) + Vector3.Dot(rnB, b.InvI * rnB);
        if (k <= 0)
            return;
        float m = 1 / k;
        if (j.MaxLength > 0)
            LinRow(ref a, ref b, rA, rB, -n, j.MaxLength - L, m, ref j.MaxImp, invH, soft, useBias);
        if (j.MinLength > 0)
            LinRow(ref a, ref b, rA, rB, n, L - j.MinLength, m, ref j.MinImp, invH, soft, useBias);
    }
    /// <summary>One unilateral linear row: s ≥ 0, ds/dt = u·(vB + wB×rB − vA − wA×rA).</summary>
    private static void LinRow(ref SolverBody a, ref SolverBody b, Vector3 rA, Vector3 rB, Vector3 u, float s, float m, ref float acc, float invH, in Softness soft, bool useBias)
    {
        float vn = Vector3.Dot(u, b.V + Vector3.Cross(b.W, rB) - a.V - Vector3.Cross(a.W, rA));
        float bias = 0, ms = 1, isc = 0;
        if (s > 0)
            bias = s * invH;
        else if (useBias)
        {
            bias = MathF.Max(soft.BiasRate * s, -MaxLinBias);
            ms = soft.MassScale;
            isc = soft.ImpulseScale;
        }
        float imp = -m * ms * (vn + bias) - isc * acc;
        float na = MathF.Max(acc + imp, 0);
        imp = na - acc;
        acc = na;
        var P = u * imp;
        a.V -= P * a.InvMass;
        a.W -= a.InvI * Vector3.Cross(rA, P);
        b.V += P * b.InvMass;
        b.W += b.InvI * Vector3.Cross(rB, P);
    }

    // ── grab: a soft spring from the world target to the anchor on B (both passes) ──
    private static void Grab(ref Joint j, ref SolverBody b, float h)
    {
        var soft = Softness.Make(j.GrabHertz, j.GrabDamping, h);
        var rB = Vector3.Transform(j.LocalB, b.Q);
        var C = b.X + rB - j.Target;
        var sB = Mat3.Skew(rB);
        var K = Mat3.Diagonal(b.InvMass) + sB * b.InvI * sB.Transpose();
        var cdot = b.V + Vector3.Cross(b.W, rB);
        var imp = -K.Solve(cdot + C * soft.BiasRate) * soft.MassScale - j.LinImp * soft.ImpulseScale;
        var old = j.LinImp;
        var na = old + imp;
        float max = j.GrabMaxForce * h;
        float nl = na.Length();
        if (max > 0 && nl > max)
            na *= max / nl;
        imp = na - old;
        j.LinImp = na;
        b.V += imp * b.InvMass;
        b.W += b.InvI * Vector3.Cross(rB, imp);
    }
}

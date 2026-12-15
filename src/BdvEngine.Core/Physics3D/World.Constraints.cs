// [wyrdmark-physics] Joints: fixed, point (ball), hinge (doors, gates, wheels), slider (portcullis, drawers), distance (ropes,
// chains), cone and swing-twist (ragdoll-ish debris, hanging lanterns) — anchored in world space, to another body or to the
// world. Limits, motors, friction, and an optional break force / torque (a door kicked off its hinges, a plank torn loose).
using System.Numerics;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

public enum ConstraintKind3D : byte
{
    Fixed, Point, Hinge, Slider, Distance, Cone, SwingTwist
}

/// <summary>A joint in a <see cref="PhysicsWorld3D"/>.</summary>
public readonly record struct ConstraintHandle(int Index, int Generation)
{
    public static readonly ConstraintHandle None = new(-1, 0);
    public bool IsValid => Index >= 0;
}

/// <summary>A joint between <see cref="A"/> and <see cref="B"/> (<see cref="BodyHandle.None"/> or default = the world). Points and
/// axes are in WORLD space at creation. Angles in radians, distances in metres.</summary>
public struct ConstraintDesc
{
    public ConstraintKind3D Kind;
    public BodyHandle A, B;
    public Vector3 Point, PointB;
    /// <summary>Hinge / slider axis, cone / swing-twist twist axis (world).</summary>
    public Vector3 Axis;
    /// <summary>A direction perpendicular to <see cref="Axis"/> (the hinge's zero angle; 0 = picked).</summary>
    public Vector3 Normal;
    /// <summary>Limits: hinge angle, slider position, distance (min/max). Equal and zero = none (except distance).</summary>
    public float Min, Max;
    /// <summary>Cone half angle; swing-twist: normal / plane half cone angles and twist range (Min/Max).</summary>
    public float ConeAngle, PlaneConeAngle;
    /// <summary>Friction that resists rotation / sliding (N·m or N): a heavy door that stays where it is pushed.</summary>
    public float Friction;
    /// <summary>A soft limit (Hz; 0 = hard): a rope that stretches a little, a springy branch.</summary>
    public float SpringHz, SpringDamping;
    /// <summary>Break when the constraint force exceeds this (N; 0 = never) or the torque this (N·m).</summary>
    public float BreakForce, BreakTorque;

    public static ConstraintDesc Fixed(BodyHandle a, BodyHandle b) => new() { Kind = ConstraintKind3D.Fixed, A = a, B = b };
    public static ConstraintDesc Ball(BodyHandle a, BodyHandle b, Vector3 pivot) => new() { Kind = ConstraintKind3D.Point, A = a, B = b, Point = pivot, PointB = pivot };
    public static ConstraintDesc Hinge(BodyHandle a, BodyHandle b, Vector3 pivot, Vector3 axis, float minAngle = 0, float maxAngle = 0)
        => new()
        {
            Kind = ConstraintKind3D.Hinge,
            A = a,
            B = b,
            Point = pivot,
            PointB = pivot,
            Axis = axis,
            Min = minAngle,
            Max = maxAngle
        };
    public static ConstraintDesc Slider(BodyHandle a, BodyHandle b, Vector3 point, Vector3 axis, float min = 0, float max = 0)
        => new()
        {
            Kind = ConstraintKind3D.Slider,
            A = a,
            B = b,
            Point = point,
            PointB = point,
            Axis = axis,
            Min = min,
            Max = max
        };
    /// <summary>A rope / strut between two world points (Min = slack allowed below, Max = the rope's length; -1 = current distance).</summary>
    public static ConstraintDesc Distance(BodyHandle a, BodyHandle b, Vector3 pointA, Vector3 pointB, float min = -1, float max = -1)
        => new()
        {
            Kind = ConstraintKind3D.Distance,
            A = a,
            B = b,
            Point = pointA,
            PointB = pointB,
            Min = min,
            Max = max
        };
    public static ConstraintDesc Cone(BodyHandle a, BodyHandle b, Vector3 pivot, Vector3 twistAxis, float halfAngle)
        => new()
        {
            Kind = ConstraintKind3D.Cone,
            A = a,
            B = b,
            Point = pivot,
            PointB = pivot,
            Axis = twistAxis,
            ConeAngle = halfAngle
        };
    public static ConstraintDesc SwingTwist(BodyHandle a, BodyHandle b, Vector3 pivot, Vector3 twistAxis, Vector3 planeAxis, float normalCone, float planeCone, float twistMin, float twistMax)
        => new()
        {
            Kind = ConstraintKind3D.SwingTwist,
            A = a,
            B = b,
            Point = pivot,
            PointB = pivot,
            Axis = twistAxis,
            Normal = planeAxis,
            ConeAngle = normalCone,
            PlaneConeAngle = planeCone,
            Min = twistMin,
            Max = twistMax
        };
}

public delegate void ConstraintBrokeHandler(PhysicsWorld3D world, ConstraintHandle joint, float force);

public sealed partial class PhysicsWorld3D
{
    private struct JointRec
    {
        public TwoBodyConstraint? C;
        public ConstraintKind3D Kind;
        public int Gen;
        public BodyHandle A, B;
        public float BreakForce, BreakTorque;
        public bool Broken;
    }
    private JointRec[] _joints = new JointRec[64];
    private int _jointCount;
    private readonly Stack<int> _freeJoints = new();
    private BodyHandle _anchor;
    /// <summary>Raised (stepping thread) when a joint broke — it is disabled; remove it or leave it.</summary>
    public event ConstraintBrokeHandler? ConstraintBroke;

    private BodyHandle WorldAnchor()
    {
        if (IsAlive(_anchor))
            return _anchor;
        _anchor = CreateBody(RigidBodyDesc.Static(PhysicsShape.Sphere(0.01f), Vector3.Zero) with
        {
            Filter = new CollisionFilter(0x8000, 0)
        });
        return _anchor;
    }

    /// <summary>Create a joint (main/stepping thread, outside <see cref="Step"/>).</summary>
    public ConstraintHandle CreateConstraint(in ConstraintDesc d)
    {
        var a = d.A.IsValid ? d.A : WorldAnchor();
        var b = d.B.IsValid ? d.B : WorldAnchor();
        var axis = d.Axis.LengthSquared() > 1e-12f ? Vector3.Normalize(d.Axis) : Vector3.UnitY;
        var normal = d.Normal.LengthSquared() > 1e-12f ? Vector3.Normalize(d.Normal - axis * Vector3.Dot(d.Normal, axis)) : Perp(axis);
        TwoBodyConstraintSettings st;
        switch (d.Kind)
        {
            case ConstraintKind3D.Fixed:
                st = new FixedConstraintSettings { Space = ConstraintSpace.WorldSpace, AutoDetectPoint = true };
                break;
            case ConstraintKind3D.Point:
                st = new PointConstraintSettings { Space = ConstraintSpace.WorldSpace, Point1 = d.Point, Point2 = d.PointB };
                break;
            case ConstraintKind3D.Hinge:
                {
                    var h = new HingeConstraintSettings { Space = ConstraintSpace.WorldSpace, Point1 = d.Point, Point2 = d.PointB, HingeAxis1 = axis, HingeAxis2 = axis, NormalAxis1 = normal, NormalAxis2 = normal, MaxFrictionTorque = d.Friction };
                    if (d.Min != 0 || d.Max != 0)
                    {
                        h.LimitsMin = d.Min;
                        h.LimitsMax = d.Max;
                    }
                    if (d.SpringHz > 0)
                        h.LimitsSpringSettings = new SpringSettings(SpringMode.FrequencyAndDamping, d.SpringHz, d.SpringDamping);
                    st = h;
                    break;
                }
            case ConstraintKind3D.Slider:
                {
                    var s = new SliderConstraintSettings { Space = ConstraintSpace.WorldSpace, AutoDetectPoint = false, Point1 = d.Point, Point2 = d.PointB, SliderAxis1 = axis, SliderAxis2 = axis, NormalAxis1 = normal, NormalAxis2 = normal, MaxFrictionForce = d.Friction };
                    if (d.Min != 0 || d.Max != 0)
                    {
                        s.LimitsMin = d.Min;
                        s.LimitsMax = d.Max;
                    }
                    if (d.SpringHz > 0)
                        s.LimitsSpringSettings = new SpringSettings(SpringMode.FrequencyAndDamping, d.SpringHz, d.SpringDamping);
                    st = s;
                    break;
                }
            case ConstraintKind3D.Distance:
                {
                    float len = Vector3.Distance(d.Point, d.PointB);
                    var s = new DistanceConstraintSettings { Space = ConstraintSpace.WorldSpace, Point1 = d.Point, Point2 = d.PointB, MinDistance = d.Min < 0 ? len : d.Min, MaxDistance = d.Max < 0 ? len : d.Max };
                    if (d.SpringHz > 0)
                        s.LimitsSpringSettings = new SpringSettings(SpringMode.FrequencyAndDamping, d.SpringHz, d.SpringDamping);
                    st = s;
                    break;
                }
            case ConstraintKind3D.Cone:
                st = new ConeConstraintSettings { Space = ConstraintSpace.WorldSpace, Point1 = d.Point, Point2 = d.PointB, TwistAxis1 = axis, TwistAxis2 = axis, HalfConeAngle = d.ConeAngle };
                break;
            default:
                st = new SwingTwistConstraintSettings
                {
                    Space = ConstraintSpace.WorldSpace,
                    Position1 = d.Point,
                    Position2 = d.PointB,
                    TwistAxis1 = axis,
                    TwistAxis2 = axis,
                    PlaneAxis1 = normal,
                    PlaneAxis2 = normal,
                    NormalHalfConeAngle = d.ConeAngle,
                    PlaneHalfConeAngle = d.PlaneConeAngle,
                    TwistMinAngle = d.Min,
                    TwistMaxAngle = d.Max,
                    MaxFrictionTorque = d.Friction,
                };
                break;
        }
        TwoBodyConstraint c;
        var ida = a.Id;
        var idb = b.Id;
        Locks.LockRead(in ida, out var la);
        try
        {
            Locks.LockRead(in idb, out var lb);
            try
            {
                if (!la.Succeeded || !lb.Succeeded)
                    throw new ArgumentException("[physics3d] joint between bodies that don't exist");
                var ba = la.Body!;
                var bb = lb.Body!;
                c = st.CreateConstraint(in ba, in bb);
            }
            finally { Locks.UnlockRead(in lb); }
        }
        finally { Locks.UnlockRead(in la); }
        System.AddConstraint(c);
        int slot = _freeJoints.Count > 0 ? _freeJoints.Pop() : _jointCount++;
        if (slot >= _joints.Length)
            Array.Resize(ref _joints, _joints.Length * 2);
        int gen = _joints[slot].Gen + 1;
        _joints[slot] = new JointRec { C = c, Kind = d.Kind, Gen = gen, A = a, B = b, BreakForce = d.BreakForce, BreakTorque = d.BreakTorque };
        Stats.Joints++;
        return new ConstraintHandle(slot, gen);
    }

    private static Vector3 Perp(Vector3 a)
    {
        var t = MathF.Abs(a.X) < 0.9f ? Vector3.UnitX : Vector3.UnitZ;
        return Vector3.Normalize(Vector3.Cross(a, t));
    }

    private ref JointRec J(ConstraintHandle h)
    {
        if ((uint)h.Index >= (uint)_jointCount || _joints[h.Index].Gen != h.Generation || _joints[h.Index].C == null)
            throw new ArgumentException("[physics3d] stale joint handle");
        return ref _joints[h.Index];
    }
    public bool IsAlive(ConstraintHandle h) => (uint)h.Index < (uint)_jointCount && _joints[h.Index].Gen == h.Generation && _joints[h.Index].C != null;

    public void RemoveConstraint(ConstraintHandle h)
    {
        if (!IsAlive(h))
            return;
        ref var j = ref _joints[h.Index];
        System.RemoveConstraint(j.C!);
        j.C!.Dispose();
        j.C = null;
        _freeJoints.Push(h.Index);
        Stats.Joints--;
    }

    public bool IsBroken(ConstraintHandle h) => IsAlive(h) && _joints[h.Index].Broken;
    public void SetEnabled(ConstraintHandle h, bool on)
    {
        ref var j = ref J(h);
        j.C!.Enabled = on;
        if (on)
        {
            j.Broken = false;
            Wake(j.A);
            Wake(j.B);
        }
    }
    /// <summary>Current hinge angle (rad) / slider position (m); 0 for other kinds.</summary>
    public float GetJointPosition(ConstraintHandle h)
    {
        ref var j = ref J(h);
        return j.C switch
        {
            HingeConstraint hc => hc.CurrentAngle,
            SliderConstraint sc => sc.CurrentPosition,
            _ => 0
        };
    }
    /// <summary>Drive a hinge / slider to a target angle (rad) or position (m) with a position motor (Hz, damping, max torque/force).</summary>
    public void SetJointTarget(ConstraintHandle h, float target, float hz = 2, float damping = 1, float maxForce = float.MaxValue)
    {
        ref var j = ref J(h);
        var ms = new MotorSettings(hz, damping);
        ms.SetForceLimit(maxForce);
        ms.SetTorqueLimit(maxForce);
        if (j.C is HingeConstraint hc)
        {
            hc.MotorSettings = ms;
            hc.MotorState = MotorState.Position;
            hc.TargetAngle = target;
        }
        else if (j.C is SliderConstraint sc)
        {
            sc.MotorSettings = ms;
            sc.MotorState = MotorState.Position;
            sc.TargetPosition = target;
        }
        Wake(j.A);
        Wake(j.B);
    }
    /// <summary>Spin a hinge / slide a slider at a target speed (rad/s or m/s; a mill wheel, a lift), limited to maxForce.</summary>
    public void SetJointVelocity(ConstraintHandle h, float velocity, float maxForce = float.MaxValue)
    {
        ref var j = ref J(h);
        var ms = new MotorSettings(2, 1);
        ms.SetForceLimit(maxForce);
        ms.SetTorqueLimit(maxForce);
        if (j.C is HingeConstraint hc)
        {
            hc.MotorSettings = ms;
            hc.MotorState = MotorState.Velocity;
            hc.TargetAngularVelocity = velocity;
        }
        else if (j.C is SliderConstraint sc)
        {
            sc.MotorSettings = ms;
            sc.MotorState = MotorState.Velocity;
            sc.TargetVelocity = velocity;
        }
        Wake(j.A);
        Wake(j.B);
    }
    public void StopJointMotor(ConstraintHandle h)
    {
        ref var j = ref J(h);
        if (j.C is HingeConstraint hc)
            hc.MotorState = MotorState.Off;
        else if (j.C is SliderConstraint sc)
            sc.MotorState = MotorState.Off;
    }
    /// <summary>Change a distance joint's range (reel a rope in / out).</summary>
    public void SetDistanceRange(ConstraintHandle h, float min, float max)
    {
        ref var j = ref J(h);
        if (j.C is DistanceConstraint dc)
        {
            dc.SetDistance(min, max);
            Wake(j.A);
            Wake(j.B);
        }
    }

    /// <summary>The force (N) the joint applied in the last step (its position part): a rope's tension, a hinge's load.</summary>
    public float GetJointForce(ConstraintHandle h, float dt = 0)
    {
        ref var j = ref J(h);
        float lam = j.C switch
        {
            HingeConstraint hc => hc.TotalLambdaPosition.Length(),
            FixedConstraint fc => fc.TotalLambdaPosition.Length(),
            PointConstraint pc => pc.TotalLambdaPosition.Length(),
            DistanceConstraint dc => MathF.Abs(dc.TotalLambdaPosition),
            SliderConstraint sc => sc.TotalLambdaPosition.Length(),
            ConeConstraint cc => cc.TotalLambdaPosition.Length(),
            SwingTwistConstraint st => st.TotalLambdaPosition.Length(),
            _ => 0,
        };
        return lam / (dt > 0 ? dt : FixedDelta);
    }
    private float GetJointTorque(ref JointRec j, float dt)
    {
        float lam = j.C switch
        {
            HingeConstraint hc => hc.TotalLambdaRotation.Length(),
            FixedConstraint fc => fc.TotalLambdaRotation.Length(),
            SliderConstraint sc => sc.TotalLambdaRotation.Length(),
            _ => 0,
        };
        return lam / dt;
    }

    private void CheckJointBreaks(float dt)
    {
        for (int i = 0; i < _jointCount; i++)
        {
            ref var j = ref _joints[i];
            if (j.C == null || j.Broken || (j.BreakForce <= 0 && j.BreakTorque <= 0))
                continue;
            float f = j.BreakForce > 0 ? GetJointForce(new ConstraintHandle(i, j.Gen), dt) : 0;
            float t = j.BreakTorque > 0 ? GetJointTorque(ref j, dt) : 0;
            if ((j.BreakForce > 0 && f > j.BreakForce) || (j.BreakTorque > 0 && t > j.BreakTorque))
            {
                j.Broken = true;
                j.C!.Enabled = false;
                ConstraintBroke?.Invoke(this, new ConstraintHandle(i, j.Gen), MathF.Max(f, t));
            }
        }
    }

    private void ClearJoints()
    {
        for (int i = 0; i < _jointCount; i++)
        if (_joints[i].C != null)
            RemoveConstraint(new ConstraintHandle(i, _joints[i].Gen));
    }
}

// [wyrdmark-physics] Queries: ray casts, shape casts (sweeps), overlaps, broadphase box queries — single and batched, from any
// thread. Per-thread Jolt filter objects (no allocation per query), the batches run on the engine's job workers.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

/// <summary>What a query may hit: groups in <see cref="Mask"/> (default: everything solid but sensors), optionally only
/// bodies whose own mask accepts <see cref="Group"/> (Rapier's two-way interaction-group test), minus up to two bodies.</summary>
public struct QueryFilter
{
    public uint Mask;
    /// <summary>0 = don't test the hit body's mask; else the hit body's mask must contain these bits (e.g. Projectile).</summary>
    public uint Group;
    public BodyHandle Ignore, Ignore2;
    public QueryFilter(uint mask, BodyHandle ignore = default, uint group = 0)
    {
        Mask = mask;
        Group = group;
        Ignore = ignore;
        Ignore2 = default;
    }
    public static QueryFilter Default => new(CollisionGroups.All & ~CollisionGroups.Trigger);
    public static QueryFilter Only(uint mask) => new(mask);
    public QueryFilter Except(BodyHandle body)
    {
        var f = this;
        if (!f.Ignore.IsValid)
            f.Ignore = body;
        else
            f.Ignore2 = body;
        return f;
    }
    internal uint EffectiveMask => Mask == 0 ? CollisionGroups.All & ~CollisionGroups.Trigger : Mask;
    internal bool HasIgnore => Ignore.IsValid || Ignore2.IsValid;
}

/// <summary>A ray or shape-cast hit.</summary>
public struct PhysicsHit
{
    public BodyHandle Body;
    public Vector3 Point, Normal;
    /// <summary>Distance from the origin along the direction (m), and as a fraction of the cast length.</summary>
    public float Distance, Fraction;
    /// <summary>Jolt's sub-shape id (a compound child: <see cref="PhysicsShape.ChildOf"/>; a mesh / heightfield triangle).</summary>
    public uint SubShape;
    /// <summary>The hit body's <see cref="RigidBodyDesc.UserData"/>.</summary>
    public ulong UserData;
    /// <summary>For shape casts: how deep the shape already overlapped at the start (0 when it started clear).</summary>
    public float Penetration;
    public bool Hit => Body.IsValid;
}

/// <summary>One ray of a batch (<see cref="PhysicsWorld3D.RaycastBatch"/>).</summary>
public struct RayQuery
{
    public Vector3 Origin, Direction;
    public float MaxDistance;
    public QueryFilter Filter;
    public RayQuery(Vector3 origin, Vector3 direction, float maxDistance, QueryFilter filter = default)
    {
        Origin = origin;
        Direction = direction;
        MaxDistance = maxDistance;
        Filter = filter;
    }
}

public sealed partial class PhysicsWorld3D
{
    // ───────────── per-thread state ─────────────
    internal sealed class ThreadQuery
    {
        public readonly SphereShape UnitSphere = new(1f);
        public readonly BoxShape UnitBox;
        public readonly Dictionary<int, PhysicsShape> Spheres = new();
        public readonly Dictionary<long, PhysicsShape> Capsules = new();
        public ThreadQuery()
        {
            var one = Vector3.One;
            UnitBox = new BoxShape(in one, 0.0f);
        }
    }
    [ThreadStatic] private static ThreadQuery? t_q;
    internal static ThreadQuery TQ => t_q ??= new ThreadQuery();
    // set inside a batch the stepping thread is waiting on: nothing can change a body meanwhile, so Jolt's no-lock query and
    // lock interfaces are safe (and skip the per-body shared mutex every thread would otherwise hammer)
    [ThreadStatic] private static bool t_noLock;
    private nint Qh => t_noLock ? NarrowNoLock.Handle : Narrow.Handle;
    private BodyLockInterface L => t_noLock ? LocksNoLock : Locks;

    internal uint BroadMaskFor(uint groups)
    {
        uint allowed = 0;
        for (int i = 0; i < BpLayers.Length; i++)
            if (i == BpLayers.Length - 1 || (BpLayers[i].Groups & groups) != 0)
                allowed |= 1u << i;
        return allowed;
    }

    /// <summary>This thread's native filters, set for a query.</summary>
    private NativeFilters Filters(in QueryFilter f)
    {
        var nf = NativeFilters.Current;
        uint mask = f.EffectiveMask;
        nf.Set(mask, f.Group, BroadMaskFor(mask), f.Ignore.IsValid ? f.Ignore.Raw : 0xFFFFFFFF, f.Ignore2.IsValid ? f.Ignore2.Raw : 0xFFFFFFFF);
        return nf;
    }

    // ───────────── rays ─────────────

    /// <summary>Closest hit along a ray (<paramref name="direction"/> need not be normalised; <paramref name="maxDistance"/> in
    /// metres along it). Thread-safe.</summary>
    public unsafe bool Raycast(Vector3 origin, Vector3 direction, float maxDistance, out PhysicsHit hit, QueryFilter filter = default)
    {
        hit = default;
        float len = direction.Length();
        if (len < 1e-12f || maxDistance <= 0)
            return false;
        var dir = direction / len;
        var nf = Filters(in filter);
        var d = dir * maxDistance;
        RayCastResult r;
        bool got;
        EnterQuery();
        try
        {
            got = JoltNative.JPH_NarrowPhaseQuery_CastRay(Qh, &origin, &d, &r, nf.Broad, nf.Layer, filter.HasIgnore ? nf.Bodies : 0);
        }
        finally { ExitQuery(); }
        Stats.Queries++;
        if (!got)
            return false;
        hit.Body = new BodyHandle(r.BodyID.ID);
        hit.Fraction = r.Fraction;
        hit.Distance = r.Fraction * maxDistance;
        hit.Point = origin + dir * hit.Distance;
        hit.SubShape = r.subShapeID2;
        hit.Normal = SurfaceNormal(hit.Body, hit.SubShape, hit.Point, -dir);
        hit.UserData = hit.Body.Index < Rec.Length ? Rec[hit.Body.Index].UserData : 0;
        return true;
    }

    /// <summary>True when anything is hit before <paramref name="maxDistance"/> (line of sight; no normal computed).</summary>
    public unsafe bool RayBlocked(Vector3 origin, Vector3 direction, float maxDistance, QueryFilter filter = default)
    {
        float len = direction.Length();
        if (len < 1e-12f || maxDistance <= 0)
            return false;
        var nf = Filters(in filter);
        var d = direction / len * maxDistance;
        RayCastResult r;
        EnterQuery();
        try
        {
            return JoltNative.JPH_NarrowPhaseQuery_CastRay(Qh, &origin, &d, &r, nf.Broad, nf.Layer, filter.HasIgnore ? nf.Bodies : 0);
        }
        finally { ExitQuery(); Stats.Queries++; }
    }

    private unsafe Vector3 SurfaceNormal(BodyHandle b, uint subShape, Vector3 point, Vector3 fallback)
    {
        var id = b.Id;
        var li = L;
        li.LockRead(in id, out var lk);
        try
        {
            if (!lk.Succeeded)
                return fallback;
            Vector3 n;
            JoltNative.JPH_Body_GetWorldSpaceSurfaceNormal(lk.BodyHandle, subShape, &point, &n);
            return n;
        }
        finally { li.UnlockRead(in lk); }
    }

    // ───────────── shape casts ─────────────

    /// <summary>Sweep <paramref name="shape"/> from a pose along <paramref name="direction"/> × <paramref name="distance"/>; the first
    /// hit (a sword's arc, a thrown spear, "would this crate fit there"). Thread-safe.</summary>
    public bool CastShape(PhysicsShape shape, Vector3 position, Quaternion rotation, Vector3 direction, float distance, out PhysicsHit hit, QueryFilter filter = default)
        => CastShape(shape.Native, position, rotation, direction, distance, out hit, filter);

    /// <summary>A sphere sweep (melee hits, projectiles with a radius, camera collision).</summary>
    public bool SphereCast(Vector3 origin, float radius, Vector3 direction, float distance, out PhysicsHit hit, QueryFilter filter = default)
        => CastShape(SphereOf(radius).Native, origin, Quaternion.Identity, direction, distance, out hit, filter);

    /// <summary>A capsule sweep (Y-aligned at <paramref name="rotation"/>: a character-sized "can it walk there").</summary>
    public bool CapsuleCast(Vector3 center, Quaternion rotation, float halfHeight, float radius, Vector3 direction, float distance, out PhysicsHit hit, QueryFilter filter = default)
        => CastShape(CapsuleOf(halfHeight, radius).Native, center, rotation, direction, distance, out hit, filter);

    private struct CastCtx
    {
        public ShapeCastResult Best; public int Count;
    }
    [UnmanagedCallersOnly]
    private static unsafe void OnCast(nint ctx, ShapeCastResult* r)
    {
        var c = (CastCtx*)ctx;
        if (c->Count == 0 || r->Fraction < c->Best.Fraction)
            c->Best = *r;
        c->Count++;
    }

    private unsafe bool CastShape(Shape shape, Vector3 position, Quaternion rotation, Vector3 direction, float distance, out PhysicsHit hit, QueryFilter filter)
    {
        hit = default;
        float len = direction.Length();
        if (len < 1e-12f || distance <= 0)
            return false;
        var dir = direction / len;
        var nf = Filters(in filter);
        var com = Matrix4x4.CreateFromQuaternion(rotation);
        com.Translation = Vector3.Transform(shape.CenterOfMass, rotation) + position;
        var d = dir * distance;
        var baseOffset = Vector3.Zero;
        byte* settings = stackalloc byte[128];
        JoltNative.JPH_ShapeCastSettings_Init(settings);
        var ctx = new CastCtx();
        EnterQuery();
        try
        {
            JoltNative.JPH_NarrowPhaseQuery_CastShape2(Qh, shape.Handle, &com, &d, settings, &baseOffset, (int)CollisionCollectorType.ClosestHit, &OnCast, (nint)(&ctx), nf.Broad, nf.Layer, filter.HasIgnore ? nf.Bodies : 0, 0);
        }
        finally { ExitQuery(); }
        Stats.Queries++;
        if (ctx.Count == 0)
            return false;
        var r = ctx.Best;
        hit.Body = new BodyHandle(r.BodyID2.ID);
        hit.Fraction = r.Fraction;
        hit.Distance = r.Fraction * distance;
        hit.Point = r.ContactPointOn2;
        var ax = r.PenetrationAxis;
        hit.Normal = ax.LengthSquared() > 1e-12f ? -Vector3.Normalize(ax) : -dir;
        hit.Penetration = r.PenetrationDepth > 0 ? r.PenetrationDepth : 0;
        hit.SubShape = r.SubShapeID2.Value;
        hit.UserData = hit.Body.Index < Rec.Length ? Rec[hit.Body.Index].UserData : 0;
        return true;
    }

    private PhysicsShape SphereOf(float r)
    {
        var tq = TQ;
        int key = (int)MathF.Round(r * 1000);
        if (!tq.Spheres.TryGetValue(key, out var s))
        {
            if (tq.Spheres.Count > 64)
            {
                foreach (var v in tq.Spheres.Values)
                    v.Dispose();
                tq.Spheres.Clear();
            }
            tq.Spheres[key] = s = PhysicsShape.Sphere(key / 1000f);
        }
        return s;
    }
    private PhysicsShape CapsuleOf(float hh, float r)
    {
        var tq = TQ;
        long key = ((long)MathF.Round(hh * 1000) << 32) | (uint)MathF.Round(r * 1000);
        if (!tq.Capsules.TryGetValue(key, out var s))
        {
            if (tq.Capsules.Count > 64)
            {
                foreach (var v in tq.Capsules.Values)
                    v.Dispose();
                tq.Capsules.Clear();
            }
            tq.Capsules[key] = s = PhysicsShape.Capsule((key >> 32) / 1000f, (uint)key / 1000f);
        }
        return s;
    }

    // ───────────── overlaps ─────────────

    /// <summary>Bodies overlapping <paramref name="shape"/> at a pose (narrowphase: exact). Writes up to results.Length distinct
    /// bodies, returns how many. Thread-safe.</summary>
    public int Overlap(PhysicsShape shape, Vector3 position, Quaternion rotation, Span<BodyHandle> results, QueryFilter filter = default)
        => Overlap(shape.Native, Vector3.One, position, rotation, results, filter);

    /// <summary>Bodies overlapping a sphere (area damage, "who is near", pick-up radius).</summary>
    public int OverlapSphere(Vector3 center, float radius, Span<BodyHandle> results, QueryFilter filter = default)
        => Overlap(TQ.UnitSphere, new Vector3(radius), center, Quaternion.Identity, results, filter);

    /// <summary>Bodies overlapping an oriented box.</summary>
    public int OverlapBox(Vector3 center, Vector3 halfExtents, Quaternion rotation, Span<BodyHandle> results, QueryFilter filter = default)
        => Overlap(TQ.UnitBox, halfExtents, center, rotation, results, filter);

    private unsafe struct OverlapCtx
    {
        public uint* Out; public int Cap, Count;
    }
    [UnmanagedCallersOnly]
    private static unsafe void OnCollide(nint ctx, CollideShapeResult* r)
    {
        var c = (OverlapCtx*)ctx;
        uint id = r->BodyID2.ID;
        for (int i = 0; i < c->Count; i++)
        if (c->Out[i] == id)
            return;
        if (c->Count < c->Cap)
            c->Out[c->Count++] = id;
    }

    private unsafe int Overlap(Shape shape, Vector3 scale, Vector3 position, Quaternion rotation, Span<BodyHandle> results, QueryFilter filter)
    {
        var nf = Filters(in filter);
        var com = Matrix4x4.CreateFromQuaternion(rotation);
        com.Translation = Vector3.Transform(shape.CenterOfMass * scale, rotation) + position;
        byte* settings = stackalloc byte[128];
        JoltNative.JPH_CollideShapeSettings_Init(settings);
        var baseOffset = Vector3.Zero;
        fixed (BodyHandle* p = results)
        {
            var ctx = new OverlapCtx { Out = (uint*)p, Cap = results.Length };
            EnterQuery();
            try
            {
                JoltNative.JPH_NarrowPhaseQuery_CollideShape2(Qh, shape.Handle, &scale, &com, settings, &baseOffset, (int)CollisionCollectorType.AllHit, &OnCollide, (nint)(&ctx), nf.Broad, nf.Layer, filter.HasIgnore ? nf.Bodies : 0, 0);
            }
            finally { ExitQuery(); }
            Stats.Queries++;
            return ctx.Count;
        }
    }

    /// <summary>Bodies whose BOUNDS overlap a world box (broadphase only: the cheapest "what is around here"). Thread-safe.</summary>
    public unsafe int OverlapBounds(Vector3 min, Vector3 max, Span<BodyHandle> results, QueryFilter filter = default)
    {
        var nf = Filters(in filter);
        var box = new BoundingBox(min, max);
        fixed (BodyHandle* p = results)
        {
            var ctx = new BoundsCtx { Out = (uint*)p, Cap = results.Length, Count = 0 };
            EnterQuery();
            // (joltc hands the collector the body id BY VALUE)
            try
            {
                JoltNative.JPH_BroadPhaseQuery_CollideAABox(Broad.Handle, &box, &OnBoundsHit, (nint)(&ctx), nf.Broad, nf.Layer);
            }
            finally { ExitQuery(); }
            Stats.Queries++;
            return ctx.Count;
        }
    }
    private unsafe struct BoundsCtx
    {
        public uint* Out; public int Cap, Count;
    }
    [UnmanagedCallersOnly]
    private static unsafe float OnBoundsHit(nint ctx, uint id)
    {
        var c = (BoundsCtx*)ctx;
        if (c->Count < c->Cap)
            c->Out[c->Count++] = id;
        return c->Count >= c->Cap ? -1f : 1f;   // early out once full
    }

    // ───────────── batches (engine job workers) ─────────────

    private sealed class RayBatch
    {
        public PhysicsWorld3D? World;
        public bool NoLock;
        public RayQuery[]? Rays;
        public PhysicsHit[]? Hits;
        public bool[]? Blocked;
        public int Count;
        public readonly Action<int, int> Body;
        public readonly Action<int, int> BlockBody;
        public RayBatch()
        {
            // one pass through the step gate per chunk, not per ray
            Body = (i0, i1) =>
            {
                var w = World!;
                var r = Rays!;
                var h = Hits!;
                w.EnterQuery();
                t_inStep++;
                bool nl = t_noLock;
                t_noLock = NoLock;
                try
                {
                    for (int i = i0; i < i1; i++)
                    {
                        ref var q = ref r[i];
                        w.Raycast(q.Origin, q.Direction, q.MaxDistance, out h[i], q.Filter);
                    }
                }
                finally { t_noLock = nl; t_inStep--; w.ExitQuery(); }
            };
            BlockBody = (i0, i1) =>
            {
                var w = World!;
                var r = Rays!;
                var b = Blocked!;
                w.EnterQuery();
                t_inStep++;
                bool nl = t_noLock;
                t_noLock = NoLock;
                try
                {
                    for (int i = i0; i < i1; i++)
                    {
                        ref var q = ref r[i];
                        b[i] = w.RayBlocked(q.Origin, q.Direction, q.MaxDistance, q.Filter);
                    }
                }
                finally { t_noLock = nl; t_inStep--; w.ExitQuery(); }
            };
        }
    }
    private readonly Stack<RayBatch> _rayBatches = new();

    /// <summary>Cast <paramref name="count"/> rays in parallel on the engine's job workers (AI line of sight, footstep probes,
    /// sensors of 200 creatures): hits[i] answers rays[i] (<see cref="PhysicsHit.Hit"/> false = clear).</summary>
    public void RaycastBatch(RayQuery[] rays, PhysicsHit[] hits, int count = -1, int grain = 64)
    {
        int n = count < 0 ? rays.Length : count;
        var b = RentBatch();
        b.Rays = rays;
        b.Hits = hits;
        b.Count = n;
        try
        {
            Jobs.For(n, grain, b.Body);
        }
        finally { b.Rays = null; b.Hits = null; ReturnBatch(b); }
    }

    /// <summary>Line-of-sight batch: blocked[i] = something solid between rays[i].Origin and Origin + Direction × MaxDistance.</summary>
    public void RayBlockedBatch(RayQuery[] rays, bool[] blocked, int count = -1, int grain = 64)
    {
        int n = count < 0 ? rays.Length : count;
        var b = RentBatch();
        b.Rays = rays;
        b.Blocked = blocked;
        b.Count = n;
        try
        {
            Jobs.For(n, grain, b.BlockBody);
        }
        finally { b.Rays = null; b.Blocked = null; ReturnBatch(b); }
    }

    private RayBatch RentBatch()
    {
        lock (_rayBatches)
        {
            var b = _rayBatches.Count > 0 ? _rayBatches.Pop() : new RayBatch();
            b.World = this;
            b.NoLock = Environment.CurrentManagedThreadId == OwnerThread;   // the stepping thread waits on it: bodies can't change
            return b;
        }
    }
    private void ReturnBatch(RayBatch b)
    {
        lock (_rayBatches)
            _rayBatches.Push(b);
    }
}

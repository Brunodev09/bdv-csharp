// [wyrdmark-netzones] Lag compensation: a short history of every tracked object's pose (at its authority's capture times) and
// hit tests against the poses as they were at a past time — what the attacker saw when he swung or fired. Melee (arcs,
// capsules), rays (hitscan), swept spheres (projectiles, stepped at "time − the shooter's lag"). Allocation-free after Track.
// Doc: docs/native/netzones.md §6.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine.Net;

public enum NetHitShapeKind : byte
{
    Sphere, Capsule, Box
}

/// <summary>[wyrdmark-netzones] A hit volume in an object's local space (the body capsule, a head sphere, a shield box…).
/// <see cref="Part"/> is the game's (0 body, 1 head, 2 shield…).</summary>
public struct NetHitShape
{
    public NetHitShapeKind Kind;
    /// <summary>Sphere / box centre, or capsule end A.</summary>
    public Vector3 A;
    /// <summary>Capsule end B.</summary>
    public Vector3 B;
    public float Radius;
    public Vector3 HalfExtents;
    public int Part;
    public static NetHitShape Sphere(Vector3 center, float radius, int part = 0) => new() { Kind = NetHitShapeKind.Sphere, A = center, B = center, Radius = radius, Part = part };
    public static NetHitShape Capsule(Vector3 a, Vector3 b, float radius, int part = 0) => new() { Kind = NetHitShapeKind.Capsule, A = a, B = b, Radius = radius, Part = part };
    public static NetHitShape Box(Vector3 center, Vector3 halfExtents, int part = 0) => new() { Kind = NetHitShapeKind.Box, A = center, B = center, HalfExtents = halfExtents, Part = part };
    /// <summary>A standing character: a vertical capsule from the feet (y = 0) to <paramref name="height"/>.</summary>
    public static NetHitShape Character(float height, float radius, int part = 0) => Capsule(new Vector3(0, radius, 0), new Vector3(0, Math.Max(radius, height - radius), 0), radius, part);
    internal float Reach => Kind switch { NetHitShapeKind.Sphere => A.Length() + Radius, NetHitShapeKind.Capsule => MathF.Max(A.Length(), B.Length()) + Radius, _ => A.Length() + HalfExtents.Length() };
}

/// <summary>[wyrdmark-netzones] One hit of a query: the object, the shape's part, the distance along the ray / sweep (0 for
/// overlaps) and the point (world space, at the rewound pose).</summary>
public struct NetHit
{
    public uint Id;
    public int Part;
    public float Distance;
    public Vector3 Point;
    public override readonly string ToString() => $"hit #{Id} part {Part} at {Distance:F2} m";
}

/// <summary>
/// [wyrdmark-netzones] Pose history of hit volumes for lag compensation.
/// <code>
/// var hits = new NetHitHistory { Window = 1.0 };
/// repl.HitHistory = hits;                                         // every peer records what it sees (kinds with HitShapes)
/// repl.RegisterKind("troll", Make, hitShapes: …)                 // or hits.Track(netId, shapes) by hand
/// // the authority, receiving "I swung at render time t" from a client:
/// double t = NetHitHistory.RewindTime(claim.RenderTime, session.HostTime, from.Stats.RttMs / 1000, repl.InterpolationDelay);
/// int n = hits.OverlapArc(claim.Origin, claim.Forward, 2.4f, 50f * MathF.PI / 180, -0.5f, 2.2f, t, buf, ignore: attacker.NetId);
/// // projectiles: each step at host time T tests hits.SweepSphere(p0, p1, r, T − lag, …) with lag = the shooter's rewind at the shot
/// </code>
/// <para>Poses are recorded at the authority's capture times (the replication layer does it: host captures, owned states,
/// received snapshots), so the pose at time t is what a remote player saw at its render time t. Between two samples it
/// interpolates (lerp / slerp); before the oldest it uses the oldest; past the newest it holds the newest.</para>
/// <para>Threading: Record / Track on the main thread; queries on the main thread or from jobs between frames (read-only).</para>
/// </summary>
public sealed class NetHitHistory
{
    private struct Sample
    {
        public double T; public Vector3 P; public Quaternion Q;
    }
    private sealed class Tracked
    {
        public uint Id;
        public NetHitShape[] Shapes = Array.Empty<NetHitShape>();
        public float Reach;
        public Sample[] Ring = null!;
        public int Head, Count;
    }

    private readonly Dictionary<uint, Tracked> _tracks = new();
    private readonly List<Tracked> _list = new();
    private readonly Stack<Tracked> _pool = new();
    private readonly int _capacity;

    /// <summary>Seconds of history a query can go back (older samples are overwritten by the ring anyway).</summary>
    public double Window { get; set; } = 1.0;
    public int Count => _list.Count;
    public long Records
    {
        get; private set;
    }

    public NetHitHistory(int samplesPerObject = 64)
    {
        _capacity = Math.Max(4, samplesPerObject);
    }

    public bool IsTracked(uint id) => _tracks.ContainsKey(id);

    /// <summary>Tracks object <paramref name="id"/> with these local-space volumes (again: replaces them).</summary>
    public void Track(uint id, NetHitShape[] shapes)
    {
        if (!_tracks.TryGetValue(id, out var t))
        {
            t = _pool.Count > 0 ? _pool.Pop() : new Tracked { Ring = new Sample[_capacity] };
            t.Id = id;
            t.Head = 0;
            t.Count = 0;
            _tracks[id] = t;
            _list.Add(t);
        }
        t.Shapes = shapes;
        float reach = 0;
        foreach (var s in shapes)
            reach = MathF.Max(reach, s.Reach);
        t.Reach = reach;
    }

    public void Untrack(uint id)
    {
        if (!_tracks.Remove(id, out var t))
            return;
        int i = _list.IndexOf(t);
        if (i >= 0)
        {
            _list[i] = _list[^1];
            _list.RemoveAt(_list.Count - 1);
        }
        _pool.Push(t);
    }

    public void Clear()
    {
        foreach (var t in _list)
            _pool.Push(t);
        _list.Clear();
        _tracks.Clear();
    }

    /// <summary>The object's pose at host time <paramref name="time"/> (its authority captured it then).</summary>
    public void Record(uint id, double time, Vector3 position, Quaternion rotation)
    {
        if (!_tracks.TryGetValue(id, out var t))
            return;
        Records++;
        int cap = t.Ring.Length;
        if (t.Count > 0)
        {
            ref var last = ref t.Ring[(t.Head - 1 + cap) % cap];
            if (time == last.T)
            {
                last.P = position;
                last.Q = rotation;
                return;
            }
            if (time < last.T)
            {
                // a late state (unreliable reordering): insert it in order (logical i = Ring[(Head − n + i) mod cap])
                int n = t.Count, k = n;
                while (k > 0 && t.Ring[(t.Head - n + k - 1 + cap) % cap].T > time)
                    k--;
                if (k > 0 && t.Ring[(t.Head - n + k - 1 + cap) % cap].T == time)
                    return;
                if (n == cap)
                {
                    if (k == 0)
                        return;
                    n--;
                    k--;
                }   // full: the oldest goes
                for (int i = n; i > k; i--)
                    t.Ring[(t.Head - n + i + cap) % cap] = t.Ring[(t.Head - n + i - 1 + cap) % cap];
                t.Ring[(t.Head - n + k + cap) % cap] = new Sample { T = time, P = position, Q = rotation };
                t.Head = (t.Head + 1) % cap;
                t.Count = n + 1;
                return;
            }
        }
        t.Ring[t.Head] = new Sample { T = time, P = position, Q = rotation };
        t.Head = (t.Head + 1) % cap;
        if (t.Count < cap)
            t.Count++;
    }

    /// <summary>The pose at <paramref name="time"/> (interpolated); false when the object is not tracked or has no sample.</summary>
    public bool TryGetPose(uint id, double time, out Vector3 position, out Quaternion rotation)
    {
        position = default;
        rotation = Quaternion.Identity;
        return _tracks.TryGetValue(id, out var t) && Pose(t, time, out position, out rotation);
    }

    /// <summary>The oldest and newest recorded times of an object.</summary>
    public bool TryGetSpan(uint id, out double oldest, out double newest)
    {
        oldest = newest = 0;
        if (!_tracks.TryGetValue(id, out var t) || t.Count == 0)
            return false;
        int cap = t.Ring.Length;
        oldest = t.Ring[(t.Head - t.Count + cap) % cap].T;
        newest = t.Ring[(t.Head - 1 + cap) % cap].T;
        return true;
    }

    private static bool Pose(Tracked t, double time, out Vector3 p, out Quaternion q)
    {
        p = default;
        q = Quaternion.Identity;
        int n = t.Count, cap = t.Ring.Length;
        if (n == 0)
            return false;
        ref var newest = ref t.Ring[(t.Head - 1 + cap) % cap];
        if (time >= newest.T)
        {
            p = newest.P;
            q = newest.Q;
            return true;
        }
        ref var oldest = ref t.Ring[(t.Head - n + cap) % cap];
        if (time <= oldest.T)
        {
            p = oldest.P;
            q = oldest.Q;
            return true;
        }
        // binary search the bracket (the ring is sorted by time)
        int lo = 0, hi = n - 1;   // logical indices: 0 oldest … n−1 newest
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (t.Ring[(t.Head - n + mid + cap) % cap].T <= time)
                lo = mid;
            else
                hi = mid;
        }
        ref var a = ref t.Ring[(t.Head - n + lo + cap) % cap];
        ref var b = ref t.Ring[(t.Head - n + hi + cap) % cap];
        float u = (float)((time - a.T) / Math.Max(1e-9, b.T - a.T));
        p = Vector3.Lerp(a.P, b.P, u);
        q = Quaternion.Slerp(a.Q, b.Q, u);
        return true;
    }

    /// <summary>The rewind time for a claim: the client's render time, clamped to what is plausible (not in the future, not
    /// older than its round trip + interpolation delay + 50 ms, never more than <paramref name="maxRewind"/> back).</summary>
    public static double RewindTime(double claimedRenderTime, double hostNow, double rttSeconds, double interpolationDelay, double maxRewind = 0.5)
    {
        double oldest = hostNow - Math.Min(maxRewind, rttSeconds + interpolationDelay + 0.05);
        return Math.Clamp(claimedRenderTime, oldest, hostNow);
    }

    // ───────────────────────────── queries ─────────────────────────────

    /// <summary>Objects a ray hits at <paramref name="time"/>, nearest first (one hit per object: its nearest shape).</summary>
    public int Raycast(Vector3 origin, Vector3 direction, float maxDistance, double time, Span<NetHit> hits, uint ignore = 0)
        => Sweep(origin, direction, maxDistance, 0f, time, hits, ignore);

    /// <summary>A sphere of <paramref name="radius"/> swept from <paramref name="from"/> to <paramref name="to"/> (a projectile step).
    /// Boxes are inflated by the radius (slightly generous at their corners).</summary>
    public int SweepSphere(Vector3 from, Vector3 to, float radius, double time, Span<NetHit> hits, uint ignore = 0)
    {
        var d = to - from;
        float len = d.Length();
        if (len < 1e-6f)
            return OverlapSphere(from, radius, time, hits, ignore);
        return Sweep(from, d / len, len, radius, time, hits, ignore);
    }

    private int Sweep(Vector3 origin, Vector3 dir, float maxDist, float inflate, double time, Span<NetHit> hits, uint ignore)
    {
        int n = 0;
        foreach (var t in _list)
        {
            if (t.Id == ignore || !Pose(t, time, out var p, out var q))
                continue;
            // broad: distance from the object's centre to the ray segment
            var toC = p - origin;
            float along = Math.Clamp(Vector3.Dot(toC, dir), 0, maxDist);
            if (Vector3.DistanceSquared(origin + dir * along, p) > Sq(t.Reach + inflate))
                continue;
            var inv = Quaternion.Conjugate(q);
            var lo = Vector3.Transform(origin - p, inv);
            var ld = Vector3.Transform(dir, inv);
            float best = float.MaxValue;
            int part = 0;
            foreach (ref readonly var s in t.Shapes.AsSpan())
            {
                float h = s.Kind switch
                {
                    NetHitShapeKind.Sphere => RaySphere(lo, ld, s.A, s.Radius + inflate),
                    NetHitShapeKind.Capsule => RayCapsule(lo, ld, s.A, s.B, s.Radius + inflate),
                    _ => RayBox(lo, ld, s.A, s.HalfExtents + new Vector3(inflate)),
                };
                if (h >= 0 && h <= maxDist && h < best)
                {
                    best = h;
                    part = s.Part;
                }
            }
            if (best == float.MaxValue)
                continue;
            n = Insert(hits, n, new NetHit { Id = t.Id, Part = part, Distance = best, Point = origin + dir * best });
        }
        return n;
    }

    /// <summary>Objects whose volumes a sphere overlaps at <paramref name="time"/>.</summary>
    public int OverlapSphere(Vector3 center, float radius, double time, Span<NetHit> hits, uint ignore = 0)
        => OverlapCapsule(center, center, radius, time, hits, ignore);

    /// <summary>Objects whose volumes a capsule (a weapon's swept blade, a shield bash) overlaps at <paramref name="time"/>.</summary>
    public int OverlapCapsule(Vector3 a, Vector3 b, float radius, double time, Span<NetHit> hits, uint ignore = 0)
    {
        int n = 0;
        foreach (var t in _list)
        {
            if (t.Id == ignore || !Pose(t, time, out var p, out var q))
                continue;
            if (SegPointDist(a, b, p) > t.Reach + radius)
                continue;
            var inv = Quaternion.Conjugate(q);
            var la = Vector3.Transform(a - p, inv);
            var lb = Vector3.Transform(b - p, inv);
            float best = float.MaxValue;
            int part = 0;
            Vector3 pt = default;
            foreach (ref readonly var s in t.Shapes.AsSpan())
            {
                float d;
                Vector3 c;
                switch (s.Kind)
                {
                    case NetHitShapeKind.Sphere:
                        d = SegPointDist(la, lb, s.A, out c) - s.Radius;
                        break;
                    case NetHitShapeKind.Capsule:
                        d = SegSegDist(la, lb, s.A, s.B, out c) - s.Radius;
                        break;
                    default:
                        d = SegBoxDist(la, lb, s.A, s.HalfExtents, out c);
                        break;
                }
                if (d <= radius && d < best)
                {
                    best = d;
                    part = s.Part;
                    pt = c;
                }
            }
            if (best == float.MaxValue)
                continue;
            n = Insert(hits, n, new NetHit { Id = t.Id, Part = part, Distance = 0, Point = p + Vector3.Transform(pt, q) });
        }
        return n;
    }

    /// <summary>A melee swing: objects with a volume within <paramref name="range"/> of <paramref name="origin"/>, inside the
    /// horizontal sector of half-angle <paramref name="halfAngle"/> (radians) around <paramref name="forward"/>, between
    /// <paramref name="heightMin"/> and <paramref name="heightMax"/> above the origin. Nearest first.</summary>
    public int OverlapArc(Vector3 origin, Vector3 forward, float range, float halfAngle, float heightMin, float heightMax, double time, Span<NetHit> hits, uint ignore = 0)
    {
        var f = new Vector2(forward.X, forward.Z);
        if (f.LengthSquared() < 1e-8f)
            f = Vector2.UnitY;
        else
            f = Vector2.Normalize(f);
        int n = 0;
        foreach (var t in _list)
        {
            if (t.Id == ignore || !Pose(t, time, out var p, out var q))
                continue;
            if (Vector3.Distance(origin, p) > range + t.Reach)
                continue;
            float best = float.MaxValue;
            int part = 0;
            Vector3 bestPt = default;
            var inv = Quaternion.Conjugate(q);
            var lo = Vector3.Transform(origin - p, inv);
            foreach (ref readonly var s in t.Shapes.AsSpan())
            {
                // the point of the shape nearest the origin (local), back to world
                Vector3 c;
                switch (s.Kind)
                {
                    case NetHitShapeKind.Sphere:
                        c = s.A;
                        break;
                    case NetHitShapeKind.Capsule:
                        SegPointDist(s.A, s.B, lo, out c);
                        break;
                    default:
                        c = Vector3.Clamp(lo, s.A - s.HalfExtents, s.A + s.HalfExtents);
                        break;
                }
                float shrink = s.Kind == NetHitShapeKind.Box ? 0 : s.Radius;
                var w = p + Vector3.Transform(c, q);
                var d3 = w - origin;
                float dist = MathF.Max(0, d3.Length() - shrink);
                if (dist > range)
                    continue;
                float dy = d3.Y;
                if (dy + shrink < heightMin || dy - shrink > heightMax)
                    continue;
                var h2 = new Vector2(d3.X, d3.Z);
                float hl = h2.Length();
                if (hl > shrink + 0.05f)
                {
                    // the sector widened by the shape's radius at that distance
                    float cosA = Vector2.Dot(h2 / hl, f);
                    float slack = MathF.Asin(MathF.Min(1f, shrink / hl));
                    if (cosA < MathF.Cos(MathF.Min(MathF.PI, halfAngle + slack)))
                        continue;
                }
                if (dist < best)
                {
                    best = dist;
                    part = s.Part;
                    bestPt = w;
                }
            }
            if (best == float.MaxValue)
                continue;
            n = Insert(hits, n, new NetHit { Id = t.Id, Part = part, Distance = best, Point = bestPt });
        }
        return n;
    }

    /// <summary>Is <paramref name="point"/> within <paramref name="tolerance"/> of the object's volumes at <paramref name="time"/>?
    /// (Validating a client's "I hit it here".)</summary>
    public bool Validate(uint id, Vector3 point, double time, float tolerance)
    {
        if (!_tracks.TryGetValue(id, out var t) || !Pose(t, time, out var p, out var q))
            return false;
        var lp = Vector3.Transform(point - p, Quaternion.Conjugate(q));
        foreach (ref readonly var s in t.Shapes.AsSpan())
        {
            float d = s.Kind switch
            {
                NetHitShapeKind.Sphere => Vector3.Distance(lp, s.A) - s.Radius,
                NetHitShapeKind.Capsule => SegPointDist(s.A, s.B, lp) - s.Radius,
                _ => Vector3.Distance(lp, Vector3.Clamp(lp, s.A - s.HalfExtents, s.A + s.HalfExtents)),
            };
            if (d <= tolerance)
                return true;
        }
        return false;
    }

    // ───────────────────────────── geometry ─────────────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static float Sq(float v) => v * v;

    private static int Insert(Span<NetHit> hits, int n, in NetHit h)
    {
        if (hits.Length == 0)
            return 0;
        int i = Math.Min(n, hits.Length - 1);
        if (n == hits.Length && hits[^1].Distance <= h.Distance)
            return n;   // full and farther than everything
        while (i > 0 && hits[i - 1].Distance > h.Distance)
        {
            if (i < hits.Length)
                hits[i] = hits[i - 1];
            i--;
        }
        hits[i] = h;
        return Math.Min(n + 1, hits.Length);
    }

    private static float RaySphere(Vector3 o, Vector3 d, Vector3 c, float r)
    {
        var m = o - c;
        float b = Vector3.Dot(m, d), cc = Vector3.Dot(m, m) - r * r;
        if (cc <= 0)
            return 0;                 // inside
        if (b > 0)
            return -1;
        float disc = b * b - cc;
        if (disc < 0)
            return -1;
        return -b - MathF.Sqrt(disc);
    }

    private static float RayCapsule(Vector3 o, Vector3 d, Vector3 a, Vector3 b, float r)
    {
        var ab = b - a;
        float abl = ab.LengthSquared();
        if (abl < 1e-10f)
            return RaySphere(o, d, a, r);
        // the infinite cylinder, then the caps
        var ao = o - a;
        float abd = Vector3.Dot(ab, d), abao = Vector3.Dot(ab, ao);
        float A = abl - abd * abd, B = abl * Vector3.Dot(ao, d) - abao * abd, C = abl * Vector3.Dot(ao, ao) - abao * abao - r * r * abl;
        float best = -1;
        if (A > 1e-10f)
        {
            float disc = B * B - A * C;
            if (disc >= 0)
            {
                float t = (-B - MathF.Sqrt(disc)) / A;
                float y = abao + t * abd;
                if (C <= 0 && y >= 0 && y <= abl)
                    return 0;   // inside the cylinder part
                if (t >= 0 && y > 0 && y < abl)
                    best = t;
            }
        }
        float s1 = RaySphere(o, d, a, r), s2 = RaySphere(o, d, b, r);
        if (s1 >= 0 && (best < 0 || s1 < best))
            best = s1;
        if (s2 >= 0 && (best < 0 || s2 < best))
            best = s2;
        return best;
    }

    private static float RayBox(Vector3 o, Vector3 d, Vector3 c, Vector3 he)
    {
        var lo = c - he - o;
        var hi = c + he - o;
        float tmin = 0, tmax = float.MaxValue;
        for (int i = 0; i < 3; i++)
        {
            float di = i == 0 ? d.X : i == 1 ? d.Y : d.Z, l = i == 0 ? lo.X : i == 1 ? lo.Y : lo.Z, h = i == 0 ? hi.X : i == 1 ? hi.Y : hi.Z;
            if (MathF.Abs(di) < 1e-9f)
            {
                if (l > 0 || h < 0)
                    return -1;
                continue;
            }
            float t1 = l / di, t2 = h / di;
            if (t1 > t2)
                (t1, t2) = (t2, t1);
            tmin = MathF.Max(tmin, t1);
            tmax = MathF.Min(tmax, t2);
            if (tmin > tmax)
                return -1;
        }
        return tmin;
    }

    private static float SegPointDist(Vector3 a, Vector3 b, Vector3 p) => SegPointDist(a, b, p, out _);
    private static float SegPointDist(Vector3 a, Vector3 b, Vector3 p, out Vector3 closest)
    {
        var ab = b - a;
        float l = ab.LengthSquared();
        float t = l < 1e-10f ? 0 : Math.Clamp(Vector3.Dot(p - a, ab) / l, 0, 1);
        closest = a + ab * t;
        return Vector3.Distance(p, closest);
    }

    /// <summary>Distance between segments p1-q1 and p2-q2; <paramref name="onSecond"/> = the closest point on the second.</summary>
    private static float SegSegDist(Vector3 p1, Vector3 q1, Vector3 p2, Vector3 q2, out Vector3 onSecond)
    {
        var d1 = q1 - p1;
        var d2 = q2 - p2;
        var r = p1 - p2;
        float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
        float s, t;
        if (a <= 1e-10f && e <= 1e-10f)
        {
            onSecond = p2;
            return Vector3.Distance(p1, p2);
        }
        if (a <= 1e-10f)
        {
            s = 0;
            t = Math.Clamp(f / e, 0, 1);
        }
        else
        {
            float c = Vector3.Dot(d1, r);
            if (e <= 1e-10f)
            {
                t = 0;
                s = Math.Clamp(-c / a, 0, 1);
            }
            else
            {
                float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                s = denom > 1e-10f ? Math.Clamp((b * f - c * e) / denom, 0, 1) : 0;
                t = (b * s + f) / e;
                if (t < 0)
                {
                    t = 0;
                    s = Math.Clamp(-c / a, 0, 1);
                }
                else if (t > 1)
                {
                    t = 1;
                    s = Math.Clamp((b - c) / a, 0, 1);
                }
            }
        }
        var c1 = p1 + d1 * s;
        onSecond = p2 + d2 * t;
        return Vector3.Distance(c1, onSecond);
    }

    private static float SegBoxDist(Vector3 a, Vector3 b, Vector3 c, Vector3 he, out Vector3 closest)
    {
        // a few steps of alternating projection (segment ↔ box): exact for the usual short blades, conservative otherwise
        var min = c - he;
        var max = c + he;
        var p = Vector3.Clamp((a + b) * 0.5f, min, max);
        Vector3 s = a;
        for (int i = 0; i < 6; i++)
        {
            SegPointDist(a, b, p, out s);
            p = Vector3.Clamp(s, min, max);
        }
        closest = p;
        return Vector3.Distance(s, p);
    }
}

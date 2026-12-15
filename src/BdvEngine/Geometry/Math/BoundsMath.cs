using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>
/// A bounding sphere (value type). <see cref="Empty"/> has a negative radius; growing an empty sphere by a point makes it
/// that point. <see cref="FromPoints(ReadOnlySpan{Vector3})"/> centres on the points' box and takes the farthest point
/// (three.js <c>Sphere.setFromPoints</c> / <c>computeBoundingSphere</c>, so culling and LOD distances agree with a
/// ported game); <see cref="FromPointsTight"/> is Ritter's tighter fit.
/// </summary>
public readonly struct BoundingSphere : IEquatable<BoundingSphere>
{
    public readonly Vector3 Center;
    public readonly float Radius;

    public BoundingSphere(Vector3 center, float radius)
    {
        Center = center;
        Radius = radius;
    }

    public static BoundingSphere Empty => new(Vector3.Zero, -1);
    public bool IsEmpty => Radius < 0;

    /// <summary>Centre = the points' box centre, radius = the farthest point from it.</summary>
    public static BoundingSphere FromPoints(ReadOnlySpan<Vector3> points)
    {
        if (points.IsEmpty)
            return Empty;
        var b = BoundsMath.FromPoints(points);
        var c = b.Center;
        float r2 = 0;
        foreach (var p in points)
            r2 = MathF.Max(r2, Vector3.DistanceSquared(c, p));
        return new BoundingSphere(c, MathF.Sqrt(r2));
    }

    /// <summary>Ritter's sphere: usually a few % tighter than <see cref="FromPoints(ReadOnlySpan{Vector3})"/>, never larger
    /// than needed to hold every point.</summary>
    public static BoundingSphere FromPointsTight(ReadOnlySpan<Vector3> points)
    {
        if (points.IsEmpty)
            return Empty;
        var p0 = points[0];
        var a = Farthest(points, p0);
        var b = Farthest(points, a);
        var c = (a + b) * 0.5f;
        float r = Vector3.Distance(a, b) * 0.5f;
        foreach (var p in points)
        {
            float d = Vector3.Distance(p, c);
            if (d <= r)
                continue;
            float nr = (r + d) * 0.5f;
            c += (p - c) * ((nr - r) / d);
            r = nr;
        }
        return new BoundingSphere(c, r * (1 + 1e-6f));

        static Vector3 Farthest(ReadOnlySpan<Vector3> pts, Vector3 from)
        {
            var best = from;
            float bd = -1;
            foreach (var p in pts)
            {
                float d = Vector3.DistanceSquared(p, from);
                if (d > bd)
                {
                    bd = d;
                    best = p;
                }
            }
            return best;
        }
    }

    public bool Contains(Vector3 p) => Vector3.DistanceSquared(p, Center) <= Radius * Radius;
    /// <summary>Signed distance from the surface (negative inside).</summary>
    public float DistanceTo(Vector3 p) => Vector3.Distance(p, Center) - Radius;
    public bool Intersects(in BoundingSphere s)
    {
        float r = Radius + s.Radius;
        return Vector3.DistanceSquared(Center, s.Center) <= r * r;
    }
    public bool Intersects(in Bounds b) => Vector3.DistanceSquared(b.ClosestPoint(Center), Center) <= Radius * Radius;
    public bool Intersects(in Plane plane) => MathF.Abs(Plane.DotCoordinate(plane, Center)) <= Radius;
    /// <summary>The closest point inside the sphere.</summary>
    public Vector3 ClampPoint(Vector3 p)
    {
        float d2 = Vector3.DistanceSquared(Center, p);
        if (d2 <= Radius * Radius)
            return p;
        return Center + (p - Center) * (Radius / MathF.Sqrt(d2));
    }
    public Bounds GetBounds() => IsEmpty ? BoundsMath.Empty : new Bounds(Center - new Vector3(Radius), Center + new Vector3(Radius));
    /// <summary>The sphere under a transform: centre moved, radius × the largest axis scale.</summary>
    public BoundingSphere Transform(in Matrix4x4 m)
    {
        float sx = new Vector3(m.M11, m.M12, m.M13).LengthSquared(), sy = new Vector3(m.M21, m.M22, m.M23).LengthSquared(), sz = new Vector3(m.M31, m.M32, m.M33).LengthSquared();
        return new BoundingSphere(Vector3.Transform(Center, m), Radius * MathF.Sqrt(MathF.Max(sx, MathF.Max(sy, sz))));
    }
    public BoundingSphere Translate(Vector3 o) => new(Center + o, Radius);
    /// <summary>Grow just enough to hold <paramref name="p"/> (moves the centre toward it).</summary>
    public BoundingSphere Encapsulate(Vector3 p)
    {
        if (IsEmpty)
            return new BoundingSphere(p, 0);
        float d = Vector3.Distance(p, Center);
        if (d <= Radius)
            return this;
        float nr = (Radius + d) * 0.5f;
        return new BoundingSphere(Center + (p - Center) * ((nr - Radius) / d), nr);
    }
    /// <summary>The smallest sphere holding both.</summary>
    public BoundingSphere Union(in BoundingSphere s)
    {
        if (s.IsEmpty)
            return this;
        if (IsEmpty)
            return s;
        float d = Vector3.Distance(Center, s.Center);
        if (d + s.Radius <= Radius)
            return this;
        if (d + Radius <= s.Radius)
            return s;
        float r = (d + Radius + s.Radius) * 0.5f;
        return new BoundingSphere(Center + (s.Center - Center) * ((r - Radius) / d), r);
    }

    public bool Equals(BoundingSphere o) => Center == o.Center && Radius == o.Radius;
    public override bool Equals(object? obj) => obj is BoundingSphere s && Equals(s);
    public override int GetHashCode() => HashCode.Combine(Center, Radius);
    public override string ToString() => $"Sphere({Center:F3}, r {Radius:F3})";
}

/// <summary>
/// Box operations for <see cref="Bounds"/> (three.js <c>Box3</c> behaviour on the engine's immutable AABB): the empty
/// box (min +∞, max −∞) that grows by points, unions and intersections, transforms, distance and clamping, and
/// box-vs-sphere / plane / triangle tests (separating axes).
/// </summary>
public static class BoundsMath
{
    /// <summary>The empty box: growing it by anything gives exactly that thing.</summary>
    public static readonly Bounds Empty = new(new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));

    public static bool IsEmpty(this in Bounds b) => b.Max.X < b.Min.X || b.Max.Y < b.Min.Y || b.Max.Z < b.Min.Z;

    public static Bounds FromPoints(ReadOnlySpan<Vector3> points)
    {
        var mn = new Vector3(float.PositiveInfinity);
        var mx = new Vector3(float.NegativeInfinity);
        foreach (var p in points)
        {
            mn = Vector3.Min(mn, p);
            mx = Vector3.Max(mx, p);
        }
        return new Bounds(mn, mx);
    }

    public static Bounds Encapsulate(this in Bounds b, Vector3 p) => new(Vector3.Min(b.Min, p), Vector3.Max(b.Max, p));
    public static Bounds Encapsulate(this in Bounds b, in Bounds o) => new(Vector3.Min(b.Min, o.Min), Vector3.Max(b.Max, o.Max));
    /// <summary>Grow by <paramref name="v"/> on each side (negative shrinks).</summary>
    public static Bounds Expand(this in Bounds b, Vector3 v) => new(b.Min - v, b.Max + v);
    /// <summary>The overlap (empty when disjoint).</summary>
    public static Bounds Intersection(this in Bounds b, in Bounds o)
    {
        var r = new Bounds(Vector3.Max(b.Min, o.Min), Vector3.Min(b.Max, o.Max));
        return r.IsEmpty() ? Empty : r;
    }
    public static bool Contains(this in Bounds b, in Bounds o) => o.Min.X >= b.Min.X && o.Min.Y >= b.Min.Y && o.Min.Z >= b.Min.Z && o.Max.X <= b.Max.X && o.Max.Y <= b.Max.Y && o.Max.Z <= b.Max.Z;
    public static float DistanceTo(this in Bounds b, Vector3 p) => Vector3.Distance(b.ClosestPoint(p), p);
    /// <summary>The AABB of the box under <paramref name="m"/> (exact for affine matrices; empty stays empty).</summary>
    public static Bounds Transform(this in Bounds b, in Matrix4x4 m) => b.IsEmpty() ? b : Frustum.TransformBounds(b, m);
    public static Bounds Translate(this in Bounds b, Vector3 o) => new(b.Min + o, b.Max + o);
    public static BoundingSphere GetBoundingSphere(this in Bounds b) => b.IsEmpty() ? BoundingSphere.Empty : new BoundingSphere(b.Center, b.Size.Length() * 0.5f);
    public static bool Intersects(this in Bounds b, in BoundingSphere s) => s.Intersects(b);
    /// <summary>True when the plane passes through the box.</summary>
    public static bool Intersects(this in Bounds b, in Plane p)
    {
        float r = MathF.Abs(p.Normal.X) * b.Extents.X + MathF.Abs(p.Normal.Y) * b.Extents.Y + MathF.Abs(p.Normal.Z) * b.Extents.Z;
        return MathF.Abs(Plane.DotCoordinate(p, b.Center)) <= r;
    }

    /// <summary>Exact box–triangle overlap (13 separating axes, Akenine-Möller).</summary>
    public static bool Intersects(this in Bounds b, Vector3 a, Vector3 bb, Vector3 c)
    {
        if (b.IsEmpty())
            return false;
        var ctr = b.Center;
        var e = b.Extents;
        var v0 = a - ctr;
        var v1 = bb - ctr;
        var v2 = c - ctr;
        var f0 = v1 - v0;
        var f1 = v2 - v1;
        var f2 = v0 - v2;
        Span<Vector3> axes = stackalloc Vector3[13];
        int n = 0;
        for (int k = 0; k < 3; k++)
        {
            var u = k == 0 ? Vector3.UnitX : k == 1 ? Vector3.UnitY : Vector3.UnitZ;
            axes[n++] = Vector3.Cross(u, f0);
            axes[n++] = Vector3.Cross(u, f1);
            axes[n++] = Vector3.Cross(u, f2);
        }
        axes[n++] = Vector3.UnitX;
        axes[n++] = Vector3.UnitY;
        axes[n++] = Vector3.UnitZ;
        axes[n++] = Vector3.Cross(f0, f1);
        for (int i = 0; i < n; i++)
        {
            var ax = axes[i];
            if (ax.LengthSquared() < 1e-20f)
                continue;
            float p0 = Vector3.Dot(v0, ax), p1 = Vector3.Dot(v1, ax), p2 = Vector3.Dot(v2, ax);
            float r = e.X * MathF.Abs(ax.X) + e.Y * MathF.Abs(ax.Y) + e.Z * MathF.Abs(ax.Z);
            if (MathF.Max(-MathF.Max(p0, MathF.Max(p1, p2)), MathF.Min(p0, MathF.Min(p1, p2))) > r)
                return false;
        }
        return true;
    }
}

/// <summary>Ray queries (three.js <c>Ray</c> behaviour): closest points and distances, and intersections with spheres,
/// boxes, planes and triangles returning the distance along the ray. The ray's direction is unit length.</summary>
public static class RayMath
{
    public static Vector3 ClosestPoint(this in Ray r, Vector3 p) => r.At(MathF.Max(0, Vector3.Dot(p - r.Origin, r.Direction)));
    public static float DistanceSquaredTo(this in Ray r, Vector3 p) => Vector3.DistanceSquared(r.ClosestPoint(p), p);
    public static float DistanceTo(this in Ray r, Vector3 p) => MathF.Sqrt(r.DistanceSquaredTo(p));

    /// <summary>Squared distance between the ray and the segment [v0, v1], with the closest points on both.</summary>
    public static float DistanceSquaredToSegment(this in Ray r, Vector3 v0, Vector3 v1, out Vector3 onRay, out Vector3 onSegment)
    {
        // Eberly's ray–segment distance (the algorithm three.js uses too)
        var segCenter = (v0 + v1) * 0.5f;
        var segDir = Vector3.Normalize(v1 - v0);
        var diff = r.Origin - segCenter;
        float segExtent = Vector3.Distance(v0, v1) * 0.5f;
        float a01 = -Vector3.Dot(r.Direction, segDir), b0 = Vector3.Dot(diff, r.Direction), b1 = -Vector3.Dot(diff, segDir);
        float c = diff.LengthSquared(), det = MathF.Abs(1 - a01 * a01);
        float s0, s1, sqrDist, extDet;
        if (det > 0)
        {
            s0 = a01 * b1 - b0;
            s1 = a01 * b0 - b1;
            extDet = segExtent * det;
            if (s0 >= 0)
            {
                if (s1 >= -extDet)
                {
                    if (s1 <= extDet)
                    {
                        float invDet = 1 / det;
                        s0 *= invDet;
                        s1 *= invDet;
                        sqrDist = s0 * (s0 + a01 * s1 + 2 * b0) + s1 * (a01 * s0 + s1 + 2 * b1) + c;
                    }
                    else
                    {
                        s1 = segExtent;
                        s0 = MathF.Max(0, -(a01 * s1 + b0));
                        sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
                    }
                }
                else
                {
                    s1 = -segExtent;
                    s0 = MathF.Max(0, -(a01 * s1 + b0));
                    sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
                }
            }
            else
            {
                if (s1 <= -extDet)
                {
                    s0 = MathF.Max(0, -(-a01 * segExtent + b0));
                    s1 = s0 > 0 ? -segExtent : MathF.Min(MathF.Max(-segExtent, -b1), segExtent);
                    sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
                }
                else if (s1 <= extDet)
                {
                    s0 = 0;
                    s1 = MathF.Min(MathF.Max(-segExtent, -b1), segExtent);
                    sqrDist = s1 * (s1 + 2 * b1) + c;
                }
                else
                {
                    s0 = MathF.Max(0, -(a01 * segExtent + b0));
                    s1 = s0 > 0 ? segExtent : MathF.Min(MathF.Max(-segExtent, -b1), segExtent);
                    sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
                }
            }
        }
        else
        {
            s1 = a01 > 0 ? -segExtent : segExtent;
            s0 = MathF.Max(0, -(a01 * s1 + b0));
            sqrDist = -s0 * s0 + s1 * (s1 + 2 * b1) + c;
        }
        onRay = r.At(s0);
        onSegment = segCenter + segDir * s1;
        return MathF.Max(0, sqrDist);
    }

    /// <summary>Distance along the ray to the sphere (from inside: to the exit point).</summary>
    public static bool Intersect(this in Ray r, in BoundingSphere s, out float t)
    {
        t = 0;
        var v = s.Center - r.Origin;
        float tca = Vector3.Dot(v, r.Direction);
        float d2 = v.LengthSquared() - tca * tca, r2 = s.Radius * s.Radius;
        if (d2 > r2)
            return false;
        float thc = MathF.Sqrt(r2 - d2), t0 = tca - thc, t1 = tca + thc;
        if (t1 < 0)
            return false;
        t = t0 < 0 ? t1 : t0;
        return true;
    }

    /// <summary>Distance along the ray to the box (0 when the origin is inside).</summary>
    public static bool Intersect(this in Ray r, in Bounds b, out float t)
    {
        t = 0;
        float tmin = 0, tmax = float.PositiveInfinity;
        for (int a = 0; a < 3; a++)
        {
            float o = a == 0 ? r.Origin.X : a == 1 ? r.Origin.Y : r.Origin.Z, d = a == 0 ? r.Direction.X : a == 1 ? r.Direction.Y : r.Direction.Z;
            float mn = a == 0 ? b.Min.X : a == 1 ? b.Min.Y : b.Min.Z, mx = a == 0 ? b.Max.X : a == 1 ? b.Max.Y : b.Max.Z;
            if (MathF.Abs(d) < 1e-12f)
            {
                if (o < mn || o > mx)
                    return false;
                continue;
            }
            float inv = 1 / d, t1 = (mn - o) * inv, t2 = (mx - o) * inv;
            if (t1 > t2)
                (t1, t2) = (t2, t1);
            tmin = MathF.Max(tmin, t1);
            tmax = MathF.Min(tmax, t2);
            if (tmin > tmax)
                return false;
        }
        t = tmin;
        return true;
    }

    /// <summary>Distance along the ray to the plane (false when parallel or behind).</summary>
    public static bool Intersect(this in Ray r, in Plane p, out float t)
    {
        t = 0;
        float den = Vector3.Dot(p.Normal, r.Direction);
        float dist = Plane.DotCoordinate(p, r.Origin);
        if (MathF.Abs(den) < 1e-12f)
        {
            if (MathF.Abs(dist) > 1e-12f)
                return false;
            t = 0;
            return true;
        }
        t = -dist / den;
        return t >= 0;
    }

    /// <summary>Möller–Trumbore ray–triangle test: distance, and the barycentric weights (u for <paramref name="b"/>,
    /// v for <paramref name="c"/>). <paramref name="cullBackFaces"/> ignores triangles seen from behind (clockwise).</summary>
    public static bool IntersectTriangle(this in Ray r, Vector3 a, Vector3 b, Vector3 c, bool cullBackFaces, out float t, out float u, out float v)
    {
        t = u = v = 0;
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(r.Direction, e2);
        float det = Vector3.Dot(e1, p);
        if (cullBackFaces ? det < 1e-12f : MathF.Abs(det) < 1e-12f)
            return false;
        float inv = 1 / det;
        var s = r.Origin - a;
        u = Vector3.Dot(s, p) * inv;
        if (u < 0 || u > 1)
            return false;
        var q = Vector3.Cross(s, e1);
        v = Vector3.Dot(r.Direction, q) * inv;
        if (v < 0 || u + v > 1)
            return false;
        t = Vector3.Dot(e2, q) * inv;
        return t >= 0;
    }

    /// <summary>The ray under a transform (direction re-normalised).</summary>
    public static Ray Transform(this in Ray r, in Matrix4x4 m) => new(Vector3.Transform(r.Origin, m), Vector3.Normalize(Vector3.TransformNormal(r.Direction, m)));
}

/// <summary>Frustum tests beyond the renderer's box test: spheres and points.</summary>
public static class FrustumMath
{
    /// <summary>False only when the sphere is entirely outside one plane.</summary>
    public static bool Intersects(this in Frustum f, in BoundingSphere s)
    {
        Span<Vector4> p = stackalloc Vector4[6];
        f.CopyPlanes(p);
        for (int i = 0; i < 6; i++)
            if (p[i].X * s.Center.X + p[i].Y * s.Center.Y + p[i].Z * s.Center.Z + p[i].W < -s.Radius)
                return false;
        return true;
    }

    public static bool Contains(this in Frustum f, Vector3 point)
    {
        Span<Vector4> p = stackalloc Vector4[6];
        f.CopyPlanes(p);
        for (int i = 0; i < 6; i++)
            if (p[i].X * point.X + p[i].Y * point.Y + p[i].Z * point.Z + p[i].W < 0)
                return false;
        return true;
    }

    /// <summary>The six planes (left, right, bottom, top, near, far), normals pointing inward.</summary>
    public static void GetPlanes(this in Frustum f, Span<Plane> planes)
    {
        Span<Vector4> p = stackalloc Vector4[6];
        f.CopyPlanes(p);
        for (int i = 0; i < 6; i++)
            planes[i] = new Plane(p[i].X, p[i].Y, p[i].Z, p[i].W);
    }
}

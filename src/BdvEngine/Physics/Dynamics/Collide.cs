// [malleus-physics] 3D rigid-body dynamics: narrowphase (contact manifolds between convex shapes).
//
// Shapes are reduced to three proxies: a rounded POINT (sphere), a rounded SEGMENT (capsule) and a POLYHEDRON (box, convex
// hull, a static box or an N-gon prism for a vertical cylinder). Pairs:
//   segment–segment   closest points (2 points for parallel overlapping capsules: limbs lying on limbs)
//   segment–poly      GJK distance when the cores are apart (exact closest features), SAT (faces + edge×segment) when the
//                     core is inside; a segment lying along a face is clipped to it (2 points)
//   poly–poly         SAT with Gauss-map pruned edge pairs (Gregorius, GDC 2013), reference-face clipping, ≤ 4 points
// Every routine is allocation-free (scratch per thread) and returns speculative points up to `spec` apart.
using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine.Dynamics;

/// <summary>One contact point of a manifold: where (world, between the surfaces), how far apart (negative = overlap), an id.</summary>
public struct ManifoldPoint
{
    public Vector3 Point; public float Separation; public int Id;
}

[InlineArray(4)]
public struct Points4
{
    private ManifoldPoint _p;
}

/// <summary>Up to four points sharing one normal (from A to B).</summary>
public struct RawManifold
{
    public Vector3 Normal; public int Count; public Points4 P;
    public void Add(Vector3 p, float sep, int id)
    {
        if (Count < 4)
        {
            P[Count] = new ManifoldPoint { Point = p, Separation = sep, Id = id };
            Count++;
        }
    }
}

/// <summary>A polyhedron placed in the world (scratch: filled from a <see cref="PolyTopo"/> per test).</summary>
internal sealed class Poly
{
    public PolyTopo Topo = PolyTopo.Cube;
    public Vector3[] V = new Vector3[64];
    public Vector3[] N = new Vector3[64];
    public float[] D = new float[64];
    public int NV, NF;
    public Vector3 Center;
    public void Set(PolyTopo t, Vector3 pos, Quaternion rot, Vector3 scale)
    {
        Topo = t;
        NV = t.NV;
        NF = t.NF;
        if (V.Length < NV)
            V = new Vector3[NV * 2];
        if (N.Length < NF)
        {
            N = new Vector3[NF * 2];
            D = new float[NF * 2];
        }
        var c = Vector3.Zero;
        for (int i = 0; i < NV; i++)
        {
            var v = pos + Vector3.Transform(t.Verts[i] * scale, rot);
            V[i] = v;
            c += v;
        }
        Center = c / NV;
        var inv = new Vector3(1 / scale.X, 1 / scale.Y, 1 / scale.Z);
        for (int f = 0; f < NF; f++)
        {
            var n = Vector3.Normalize(Vector3.Transform(t.FaceNormals[f] * inv, rot));
            N[f] = n;
            D[f] = Vector3.Dot(n, V[t.FaceIdx[t.FaceStart[f]]]);
        }
    }
    public float Support(Vector3 d, out int idx)
    {
        float best = float.NegativeInfinity;
        idx = 0;
        for (int i = 0; i < NV; i++)
        {
            float s = Vector3.Dot(V[i], d);
            if (s > best)
            {
                best = s;
                idx = i;
            }
        }
        return best;
    }
    public float Min(Vector3 d)
    {
        float best = float.PositiveInfinity;
        for (int i = 0; i < NV; i++)
            best = MathF.Min(best, Vector3.Dot(V[i], d));
        return best;
    }
}

/// <summary>A shape reduced for the narrowphase.</summary>
internal struct Proxy
{
    public byte Kind;          // 0 point (sphere), 1 segment (capsule), 2 polyhedron
    public Vector3 P0, P1; public float R;
    public Poly? Poly;
}

internal static class Collide
{
    [ThreadStatic] private static Poly? _pa, _pb;
    [ThreadStatic] private static Vector3[]? _clipA, _clipB;
    [ThreadStatic] private static float[]? _clipS;
    internal static Poly ScratchA => _pa ??= new Poly();
    internal static Poly ScratchB => _pb ??= new Poly();

    /// <summary>Body shape at a world transform → proxy (poly into the given scratch).</summary>
    public static Proxy Make(in ShapeDef s, Vector3 pos, Quaternion rot, Poly scratch)
    {
        var p = pos + Vector3.Transform(s.LocalPos, rot);
        var q = rot * s.LocalRot;
        switch (s.Kind)
        {
            case ShapeKind.Sphere:
                return new Proxy { Kind = 0, P0 = p, P1 = p, R = s.Radius };
            case ShapeKind.Capsule:
                {
                    var a = Vector3.Transform(new Vector3(0, s.HalfHeight, 0), q);
                    return new Proxy { Kind = 1, P0 = p - a, P1 = p + a, R = s.Radius };
                }
            case ShapeKind.Box:
                scratch.Set(PolyTopo.Cube, p, q, s.HalfExtents);
                return new Proxy { Kind = 2, Poly = scratch };
            default:
                scratch.Set(s.Hull!.Topo, p, q, Vector3.One);
                return new Proxy { Kind = 2, Poly = scratch };
        }
    }
    public static Proxy Make(in StaticShape s, Poly scratch)
    {
        switch (s.Kind)
        {
            case StaticKind.Sphere:
                return new Proxy { Kind = 0, P0 = s.Center, P1 = s.Center, R = s.Half.X };
            case StaticKind.Capsule:
                {
                    var a = Vector3.Transform(new Vector3(0, s.Half.Y, 0), s.Rotation);
                    return new Proxy { Kind = 1, P0 = s.Center - a, P1 = s.Center + a, R = s.Half.X };
                }
            case StaticKind.Cylinder:
                scratch.Set(PolyTopo.Prism(12), s.Center, s.Rotation, s.Half);
                return new Proxy { Kind = 2, Poly = scratch };
            default:
                scratch.Set(PolyTopo.Cube, s.Center, s.Rotation, s.Half);
                return new Proxy { Kind = 2, Poly = scratch };
        }
    }

    /// <summary>The manifold between A and B (normal A → B). False when farther apart than spec.</summary>
    public static bool Pair(in Proxy a, in Proxy b, float spec, ref RawManifold m)
    {
        m.Count = 0;
        if (a.Kind < 2 && b.Kind < 2)
            return SegSeg(a.P0, a.P1, a.R, b.P0, b.P1, b.R, spec, ref m);
        if (a.Kind < 2)
        {
            bool ok = SegPoly(a.P0, a.P1, a.R, b.Poly!, spec, ref m);
            m.Normal = -m.Normal;
            return ok;
        }   // (normal came poly → segment)
        if (b.Kind < 2)
            return SegPoly(b.P0, b.P1, b.R, a.Poly!, spec, ref m);
        return PolyPoly(a.Poly!, b.Poly!, spec, ref m);
    }

    /* ───────────────────────── segment / point pairs ───────────────────────── */

    /// <summary>Closest points of segments p0p1 and q0q1 (Ericson 5.1.9).</summary>
    public static void ClosestSegSeg(Vector3 p0, Vector3 p1, Vector3 q0, Vector3 q1, out float s, out float t, out Vector3 c1, out Vector3 c2)
    {
        var d1 = p1 - p0;
        var d2 = q1 - q0;
        var r = p0 - q0;
        float a = Vector3.Dot(d1, d1), e = Vector3.Dot(d2, d2), f = Vector3.Dot(d2, r);
        const float EPS = 1e-12f;
        if (a <= EPS && e <= EPS)
        {
            s = t = 0;
            c1 = p0;
            c2 = q0;
            return;
        }
        if (a <= EPS)
        {
            s = 0;
            t = Math.Clamp(f / e, 0, 1);
        }
        else
        {
            float c = Vector3.Dot(d1, r);
            if (e <= EPS)
            {
                t = 0;
                s = Math.Clamp(-c / a, 0, 1);
            }
            else
            {
                float b = Vector3.Dot(d1, d2), denom = a * e - b * b;
                s = denom > EPS ? Math.Clamp((b * f - c * e) / denom, 0, 1) : 0;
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
        c1 = p0 + d1 * s;
        c2 = q0 + d2 * t;
    }

    public static Vector3 ClosestOnSeg(Vector3 p, Vector3 a, Vector3 b, out float t)
    {
        var ab = b - a;
        float l = Vector3.Dot(ab, ab);
        t = l > 1e-12f ? Math.Clamp(Vector3.Dot(p - a, ab) / l, 0, 1) : 0;
        return a + ab * t;
    }

    private static bool SegSeg(Vector3 p0, Vector3 p1, float ra, Vector3 q0, Vector3 q1, float rb, float spec, ref RawManifold m)
    {
        ClosestSegSeg(p0, p1, q0, q1, out _, out _, out var c1, out var c2);
        var d = c2 - c1;
        float dist = d.Length();
        float sep = dist - ra - rb;
        if (sep > spec)
            return false;
        Vector3 n;
        if (dist > 1e-4f)
            n = d / dist;
        else
        {   // [malleus-physics] the cores cross: the axes' common perpendicular, turned from A towards B — steady from step to step
            // (an arbitrary perpendicular flipped each step, and two crossed limbs pushed each other about until they flew)
            var ax = p1 - p0;
            var bx = q1 - q0;
            var cr = Vector3.Cross(ax, bx);
            var dc = (q0 + q1) * 0.5f - (p0 + p1) * 0.5f;
            if (cr.LengthSquared() > 1e-12f)
            {
                n = Vector3.Normalize(cr);
                if (Vector3.Dot(n, dc) < 0)
                    n = -n;
            }
            else
            {
                if (ax.LengthSquared() < 1e-12f)
                    ax = bx;
                var perp = ax.LengthSquared() > 1e-12f ? dc - ax * (Vector3.Dot(dc, ax) / ax.LengthSquared()) : dc;
                if (perp.LengthSquared() > 1e-12f)
                    n = Vector3.Normalize(perp);
                else if (ax.LengthSquared() > 1e-12f)
                    QMath.Basis(Vector3.Normalize(ax), out n, out _);
                else
                    n = Vector3.UnitY;
            }
        }
        m.Normal = n;
        // parallel overlapping capsules: two points at the ends of the overlap
        var da = p1 - p0;
        var db = q1 - q0;
        float la = da.Length(), lb = db.Length();
        if (la > 1e-4f && lb > 1e-4f)
        {
            var ua = da / la;
            if (MathF.Abs(Vector3.Dot(ua, db / lb)) > 0.985f)
            {
                float t0 = Vector3.Dot(q0 - p0, ua), t1 = Vector3.Dot(q1 - p0, ua);
                if (t0 > t1)
                    (t0, t1) = (t1, t0);
                t0 = MathF.Max(t0, 0);
                t1 = MathF.Min(t1, la);
                if (t1 - t0 > 0.02f)
                {
                    for (int k = 0; k < 2; k++)
                    {
                        var pa = p0 + ua * (k == 0 ? t0 : t1);
                        var pb = ClosestOnSeg(pa, q0, q1, out _);
                        float s = Vector3.Dot(pb - pa, n) - ra - rb;
                        if (s <= spec)
                            m.Add(pa + n * (ra + s * 0.5f), s, k);
                    }
                    if (m.Count > 0)
                        return true;
                }
            }
        }
        m.Add(c1 + n * (ra + sep * 0.5f), sep, 0);
        return true;
    }

    /* ───────────────────────── GJK (closest points of two point clouds) ───────────────────────── */

    private struct SV
    {
        public Vector3 A, B, W; public float U; public int IA, IB;
    }
    [InlineArray(4)]
    private struct SV4
    {
        private SV _v;
    }

    /// <summary>Distance between the convex hulls of two point sets (0 when they overlap) and the witness points.</summary>
    public static float Gjk(ReadOnlySpan<Vector3> a, ReadOnlySpan<Vector3> b, out Vector3 pa, out Vector3 pb)
    {
        SV4 s = default;
        int n = 1;
        s[0] = new SV { A = a[0], B = b[0], W = a[0] - b[0], U = 1, IA = 0, IB = 0 };
        Vector3 v = s[0].W;
        for (int iter = 0; iter < 48; iter++)
        {
            n = Reduce(ref s, n, out v);
            if (n == 4 || v.LengthSquared() < 1e-14f)
            {
                pa = pb = Witness(ref s, n, true);
                return 0;
            }
            var d = -v;
            int ia = Sup(a, d), ib = Sup(b, -d);
            var w = a[ia] - b[ib];
            float vv = Vector3.Dot(v, v);
            if (vv - Vector3.Dot(v, w) <= 1e-6f * vv + 1e-12f)
                break;   // no progress: converged
            bool dup = false;
            for (int k = 0; k < n; k++)
            if (s[k].IA == ia && s[k].IB == ib)
            {
                dup = true;
                break;
            }
            if (dup)
                break;
            s[n] = new SV { A = a[ia], B = b[ib], W = w, U = 0, IA = ia, IB = ib };
            n++;
        }
        pa = Witness(ref s, n, true);
        pb = Witness(ref s, n, false);
        return Vector3.Distance(pa, pb);
    }
    private static Vector3 Witness(ref SV4 s, int n, bool a)
    {
        var r = Vector3.Zero;
        for (int k = 0; k < n; k++)
            r += (a ? s[k].A : s[k].B) * s[k].U;
        return r;
    }
    private static int Sup(ReadOnlySpan<Vector3> p, Vector3 d)
    {
        int bi = 0;
        float b = float.NegativeInfinity;
        for (int i = 0; i < p.Length; i++)
        {
            float x = Vector3.Dot(p[i], d);
            if (x > b)
            {
                b = x;
                bi = i;
            }
        }
        return bi;
    }

    /// <summary>Closest point of the simplex to the origin; keeps the vertices of its feature (barycentric U). 4 = origin inside.</summary>
    private static int Reduce(ref SV4 s, int n, out Vector3 v)
    {
        switch (n)
        {
            case 1:
                s[0].U = 1;
                v = s[0].W;
                return 1;
            case 2:
                {
                    var a = s[0].W;
                    var e = s[1].W - a;
                    float l = Vector3.Dot(e, e);
                    float t = l > 1e-14f ? -Vector3.Dot(a, e) / l : 0;
                    if (t <= 0)
                    {
                        s[0].U = 1;
                        v = a;
                        return 1;
                    }
                    if (t >= 1)
                    {
                        s[0] = s[1];
                        s[0].U = 1;
                        v = s[0].W;
                        return 1;
                    }
                    s[0].U = 1 - t;
                    s[1].U = t;
                    v = a + e * t;
                    return 2;
                }
            case 3:
                return Tri(ref s, 0, 1, 2, out v);
            default:
                {
                    // tetrahedron: origin inside? else the best face
                    var A = s[0].W;
                    var B = s[1].W;
                    var C = s[2].W;
                    var D = s[3].W;
                    float best = float.PositiveInfinity;
                    SV4 keep = default;
                    int kn = 0;
                    v = Vector3.Zero;
                    bool any = false;
                    Span<int> fi = stackalloc int[12] { 0, 1, 2, 3, 0, 1, 3, 2, 0, 2, 3, 1 };   // + face (1,2,3) opp 0 below
                    for (int f = 0; f < 4; f++)
                    {
                        int i0, i1, i2, io;
                        if (f < 3)
                        {
                            i0 = fi[f * 4];
                            i1 = fi[f * 4 + 1];
                            i2 = fi[f * 4 + 2];
                            io = fi[f * 4 + 3];
                        }
                        else
                        {
                            i0 = 1;
                            i1 = 2;
                            i2 = 3;
                            io = 0;
                        }
                        var a = s[i0].W;
                        var nrm = Vector3.Cross(s[i1].W - a, s[i2].W - a);
                        float sp = Vector3.Dot(-a, nrm), sd = Vector3.Dot(s[io].W - a, nrm);
                        bool outside = sd * sd < 1e-20f || sp * sd < 0;
                        if (!outside)
                            continue;
                        any = true;
                        SV4 t = default;
                        t[0] = s[i0];
                        t[1] = s[i1];
                        t[2] = s[i2];
                        int tn = Tri(ref t, 0, 1, 2, out var tv);
                        float dd = tv.LengthSquared();
                        if (dd < best)
                        {
                            best = dd;
                            keep = t;
                            kn = tn;
                            v = tv;
                        }
                    }
                    if (!any)
                    {
                        v = Vector3.Zero;
                        for (int k = 0; k < 4; k++)
                            s[k].U = 0.25f;
                        return 4;
                    }
                    s = keep;
                    return kn;
                }
        }
    }
    private static int Tri(ref SV4 s, int ia, int ib, int ic, out Vector3 v)
    {
        var a = s[ia].W;
        var b = s[ib].W;
        var c = s[ic].W;
        SV va = s[ia], vb = s[ib], vc = s[ic];
        var ab = b - a;
        var ac = c - a;
        var ap = -a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0)
        {
            s[0] = va;
            s[0].U = 1;
            v = a;
            return 1;
        }
        var bp = -b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3)
        {
            s[0] = vb;
            s[0].U = 1;
            v = b;
            return 1;
        }
        float vcc = d1 * d4 - d3 * d2;
        if (vcc <= 0 && d1 >= 0 && d3 <= 0)
        {
            float t = d1 / (d1 - d3);
            s[0] = va;
            s[1] = vb;
            s[0].U = 1 - t;
            s[1].U = t;
            v = a + ab * t;
            return 2;
        }
        var cp = -c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6)
        {
            s[0] = vc;
            s[0].U = 1;
            v = c;
            return 1;
        }
        float vbb = d5 * d2 - d1 * d6;
        if (vbb <= 0 && d2 >= 0 && d6 <= 0)
        {
            float t = d2 / (d2 - d6);
            s[0] = va;
            s[1] = vc;
            s[0].U = 1 - t;
            s[1].U = t;
            v = a + ac * t;
            return 2;
        }
        float vaa = d3 * d6 - d5 * d4;
        if (vaa <= 0 && (d4 - d3) >= 0 && (d5 - d6) >= 0)
        {
            float t = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            s[0] = vb;
            s[1] = vc;
            s[0].U = 1 - t;
            s[1].U = t;
            v = b + (c - b) * t;
            return 2;
        }
        float den = 1 / (vaa + vbb + vcc);
        float vw = vbb * den, ww = vcc * den;
        s[0] = va;
        s[1] = vb;
        s[2] = vc;
        s[0].U = 1 - vw - ww;
        s[1].U = vw;
        s[2].U = ww;
        v = a + ab * vw + ac * ww;
        return 3;
    }

    /* ───────────────────────── segment (or point) vs polyhedron ───────────────────────── */

    /// <summary>Rounded segment p0p1 (radius r) against a polyhedron. Normal: poly → segment.</summary>
    private static bool SegPoly(Vector3 p0, Vector3 p1, float r, Poly poly, float spec, ref RawManifold m)
    {
        Span<Vector3> seg = stackalloc Vector3[2] { p0, p1 };
        bool point = Vector3.DistanceSquared(p0, p1) < 1e-10f;
        float dist = Gjk(point ? seg[..1] : seg, poly.V.AsSpan(0, poly.NV), out var ps, out var pp);
        if (dist > 1e-5f)
        {
            float sep = dist - r;
            if (sep > spec)
                return false;
            var n = (ps - pp) / dist;
            // a segment lying along a face: clip it to the face (two points)
            if (!point)
            {
                int bf = -1;
                float bd = 0.98f;
                for (int f = 0; f < poly.NF; f++)
                {
                    float d = Vector3.Dot(poly.N[f], n);
                    if (d > bd)
                    {
                        bd = d;
                        bf = f;
                    }
                }
                if (bf >= 0)
                {
                    var fn = poly.N[bf];
                    var dir = Vector3.Normalize(p1 - p0);
                    if (MathF.Abs(Vector3.Dot(dir, fn)) < 0.3f && ClipSegToFace(poly, bf, p0, p1, out var c0, out var c1))
                    {
                        m.Normal = fn;
                        float s0 = Vector3.Dot(fn, c0) - poly.D[bf] - r, s1 = Vector3.Dot(fn, c1) - poly.D[bf] - r;
                        if (s0 <= spec)
                            m.Add(c0 - fn * (r + s0 * 0.5f), s0, 0);
                        if (s1 <= spec)
                            m.Add(c1 - fn * (r + s1 * 0.5f), s1, 1);
                        if (m.Count > 0)
                            return true;
                    }
                }
            }
            m.Normal = n;
            m.Add(ps - n * (r + sep * 0.5f), sep, 2);
            return true;
        }
        // the core is inside: SAT over the faces (and edge × segment)
        float best = float.NegativeInfinity;
        int face = -1;
        Vector3 axis = default;
        int edge = -1;
        for (int f = 0; f < poly.NF; f++)
        {
            float s = MathF.Min(Vector3.Dot(poly.N[f], p0), Vector3.Dot(poly.N[f], p1)) - poly.D[f];
            if (s > best)
            {
                best = s;
                face = f;
            }
        }
        if (!point)
        {
            var sd = p1 - p0;
            var topo = poly.Topo;
            var mid = (p0 + p1) * 0.5f;
            for (int e = 0; e < topo.NE; e++)
            {
                var ed = poly.V[topo.EdgeB[e]] - poly.V[topo.EdgeA[e]];
                var ax = Vector3.Cross(sd, ed);
                float l = ax.Length();
                if (l < 1e-5f * sd.Length() * ed.Length() + 1e-9f)
                    continue;
                ax /= l;
                if (Vector3.Dot(ax, mid - poly.Center) < 0)
                    ax = -ax;
                float s = MathF.Min(Vector3.Dot(ax, p0), Vector3.Dot(ax, p1)) - poly.Support(ax, out _);
                if (s > best + 0.002f)
                {
                    best = s;
                    edge = e;
                    axis = ax;
                }
            }
        }
        float sepc = best - r;
        if (edge >= 0)
        {
            var topo = poly.Topo;
            ClosestSegSeg(p0, p1, poly.V[topo.EdgeA[edge]], poly.V[topo.EdgeB[edge]], out _, out _, out var cs, out var ce);
            m.Normal = axis;
            m.Add((cs + ce) * 0.5f, sepc, 3);
            return true;
        }
        var fn2 = poly.N[face];
        m.Normal = fn2;
        if (point)
        {
            m.Add(p0 - fn2 * (r + sepc * 0.5f), Vector3.Dot(fn2, p0) - poly.D[face] - r, 4);
            return true;
        }
        if (ClipSegToFace(poly, face, p0, p1, out var a0, out var a1))
        {
            float s0 = Vector3.Dot(fn2, a0) - poly.D[face] - r, s1 = Vector3.Dot(fn2, a1) - poly.D[face] - r;
            if (s0 <= spec)
                m.Add(a0 - fn2 * (r + s0 * 0.5f), s0, 5);
            if (s1 <= spec)
                m.Add(a1 - fn2 * (r + s1 * 0.5f), s1, 6);
        }
        if (m.Count == 0)
        {
            var dp = Vector3.Dot(fn2, p0) < Vector3.Dot(fn2, p1) ? p0 : p1;
            float s = Vector3.Dot(fn2, dp) - poly.D[face] - r;
            m.Add(dp - fn2 * (r + s * 0.5f), s, 7);
        }
        return true;
    }

    /// <summary>Clip a segment to the side planes of a face (the prism over the face). False when nothing is left.</summary>
    private static bool ClipSegToFace(Poly poly, int f, Vector3 a, Vector3 b, out Vector3 ca, out Vector3 cb)
    {
        var t = poly.Topo;
        int s = t.FaceStart[f], cnt = t.FaceCount[f];
        var n = poly.N[f];
        float ta = 0, tb = 1;
        var d = b - a;
        for (int i = 0; i < cnt; i++)
        {
            var v0 = poly.V[t.FaceIdx[s + i]];
            var v1 = poly.V[t.FaceIdx[s + (i + 1) % cnt]];
            var sn = Vector3.Cross(v1 - v0, n);
            float l = sn.Length();
            if (l < 1e-9f)
                continue;
            sn /= l;
            float da = Vector3.Dot(sn, a - v0), dd = Vector3.Dot(sn, d);   // inside: ≤ 0
            if (MathF.Abs(dd) < 1e-9f)
            {
                if (da > 0)
                {
                    ca = cb = a;
                    return false;
                }
                continue;
            }
            float th = -da / dd;
            if (dd > 0)
                tb = MathF.Min(tb, th);
            else
                ta = MathF.Max(ta, th);
            if (ta > tb)
            {
                ca = cb = a;
                return false;
            }
        }
        ca = a + d * ta;
        cb = a + d * tb;
        return true;
    }

    /* ───────────────────────── polyhedron vs polyhedron (SAT + clipping) ───────────────────────── */

    private static bool PolyPoly(Poly A, Poly B, float spec, ref RawManifold m)
    {
        // faces of A
        float sA = float.NegativeInfinity;
        int fA = -1;
        for (int f = 0; f < A.NF; f++)
        {
            float s = B.Min(A.N[f]) - A.D[f];
            if (s > sA)
            {
                sA = s;
                fA = f;
            }
        }
        if (sA > spec)
            return false;
        float sB = float.NegativeInfinity;
        int fB = -1;
        for (int f = 0; f < B.NF; f++)
        {
            float s = A.Min(B.N[f]) - B.D[f];
            if (s > sB)
            {
                sB = s;
                fB = f;
            }
        }
        if (sB > spec)
            return false;
        // edge pairs on Minkowski faces
        float sE = float.NegativeInfinity;
        int eA = -1, eB = -1;
        Vector3 nE = default;
        var ta = A.Topo;
        var tb = B.Topo;
        for (int i = 0; i < ta.NE; i++)
        {
            var pa = A.V[ta.EdgeA[i]];
            var ea = A.V[ta.EdgeB[i]] - pa;
            var a = A.N[ta.EdgeF0[i]];
            var b = A.N[ta.EdgeF1[i]];
            var bxa = Vector3.Cross(b, a);
            for (int j = 0; j < tb.NE; j++)
            {
                var c = -B.N[tb.EdgeF0[j]];
                var d = -B.N[tb.EdgeF1[j]];
                // arcs AB and CD intersect on the Gauss sphere?
                float cba = Vector3.Dot(c, bxa), dba = Vector3.Dot(d, bxa);
                if (cba * dba >= 0)
                    continue;
                var dxc = Vector3.Cross(d, c);
                float adc = Vector3.Dot(a, dxc), bdc = Vector3.Dot(b, dxc);
                if (adc * bdc >= 0 || cba * bdc <= 0)
                    continue;
                var pb = B.V[tb.EdgeA[j]];
                var eb = B.V[tb.EdgeB[j]] - pb;
                var ax = Vector3.Cross(ea, eb);
                float l = ax.Length();
                if (l < 0.005f * MathF.Sqrt(ea.LengthSquared() * eb.LengthSquared()))
                    continue;
                ax /= l;
                if (Vector3.Dot(ax, pa - A.Center) < 0)
                    ax = -ax;
                float s = Vector3.Dot(ax, pb - pa);
                if (s > sE)
                {
                    sE = s;
                    eA = i;
                    eB = j;
                    nE = ax;
                }
            }
        }
        if (sE > spec)
            return false;
        const float slop = 0.005f;
        float maxF = MathF.Max(sA, sB);
        if (eA >= 0 && sE > 0.9f * maxF + 0.5f * slop)
        {
            ClosestSegSeg(A.V[ta.EdgeA[eA]], A.V[ta.EdgeB[eA]], B.V[tb.EdgeA[eB]], B.V[tb.EdgeB[eB]], out _, out _, out var c1, out var c2);
            m.Normal = nE;
            m.Add((c1 + c2) * 0.5f, sE, 100 + eA * 64 + eB);
            return true;
        }
        bool refA = !(sB > 0.98f * sA + 0.5f * slop);
        Poly R = refA ? A : B, I = refA ? B : A;
        int rf = refA ? fA : fB;
        var rn = R.N[rf];
        float rd = R.D[rf];
        // incident face: most anti-parallel
        int inc = 0;
        float md = float.PositiveInfinity;
        for (int f = 0; f < I.NF; f++)
        {
            float d = Vector3.Dot(I.N[f], rn);
            if (d < md)
            {
                md = d;
                inc = f;
            }
        }
        // clip the incident polygon by the reference face's side planes
        var bufA = _clipA ??= new Vector3[128];
        var bufB = _clipB ??= new Vector3[128];
        var sepBuf = _clipS ??= new float[128];
        var it = I.Topo;
        int ns = it.FaceCount[inc], st = it.FaceStart[inc];
        if (ns > 120)
            ns = 120;
        for (int k = 0; k < ns; k++)
            bufA[k] = I.V[it.FaceIdx[st + k]];
        var rt = R.Topo;
        int rs = rt.FaceStart[rf], rc = rt.FaceCount[rf];
        for (int k = 0; k < rc && ns > 0; k++)
        {
            var v0 = R.V[rt.FaceIdx[rs + k]];
            var v1 = R.V[rt.FaceIdx[rs + (k + 1) % rc]];
            var sn = Vector3.Cross(v1 - v0, rn);
            float l = sn.Length();
            if (l < 1e-9f)
                continue;
            sn /= l;
            float sd = Vector3.Dot(sn, v0);
            ns = ClipPoly(bufA, ns, bufB, sn, sd);
            (bufA, bufB) = (bufB, bufA);
        }
        if (ns == 0)
            return false;
        // keep points under the reference face (within spec), reduce to four
        int kept = 0;
        for (int k = 0; k < ns; k++)
        {
            float s = Vector3.Dot(rn, bufA[k]) - rd;
            if (s <= spec)
            {
                bufB[kept] = bufA[k];
                sepBuf[kept] = s;
                kept++;
            }
        }
        if (kept == 0)
            return false;
        var normal = refA ? rn : -rn;
        m.Normal = normal;
        Reduce4(bufB, sepBuf, kept, rn, ref m, refA ? 0 : 1000);
        return true;
    }

    private static int ClipPoly(Vector3[] src, int n, Vector3[] dst, Vector3 pn, float pd)
    {
        int o = 0;
        for (int i = 0; i < n; i++)
        {
            var a = src[i];
            var b = src[(i + 1) % n];
            float da = Vector3.Dot(pn, a) - pd, db = Vector3.Dot(pn, b) - pd;
            if (da <= 0)
            {
                if (o < 127)
                    dst[o++] = a;
            }
            if ((da <= 0) != (db <= 0))
            {
                float t = da / (da - db);
                if (o < 127)
                    dst[o++] = a + (b - a) * t;
            }
        }
        return o;
    }

    /// <summary>Up to four of the points: the deepest, the farthest from it, the biggest triangle, the biggest quad.</summary>
    private static void Reduce4(Vector3[] p, float[] s, int n, Vector3 rn, ref RawManifold m, int idBase)
    {
        // points sit on the incident face: move them halfway to the reference face
        if (n <= 4)
        {
            for (int k = 0; k < n; k++)
                m.Add(p[k] - rn * (s[k] * 0.5f), s[k], idBase + k);
            return;
        }
        int i0 = 0;
        for (int k = 1; k < n; k++)
        if (s[k] < s[i0])
            i0 = k;
        int i1 = -1;
        float bd = -1;
        for (int k = 0; k < n; k++)
        {
            float d = Vector3.DistanceSquared(p[k], p[i0]);
            if (d > bd)
            {
                bd = d;
                i1 = k;
            }
        }
        int i2 = -1;
        float ba = 0;
        var e = p[i1] - p[i0];
        for (int k = 0; k < n; k++)
        {
            if (k == i0 || k == i1)
                continue;
            float a = Vector3.Dot(Vector3.Cross(e, p[k] - p[i0]), rn);
            if (MathF.Abs(a) > MathF.Abs(ba))
            {
                ba = a;
                i2 = k;
            }
        }
        int i3 = -1;
        float bq = 0;
        if (i2 >= 0)
            for (int k = 0; k < n; k++)
            {
                if (k == i0 || k == i1 || k == i2)
                    continue;
                // the point on the other side of the i0–i1 diagonal from i2, farthest from it
                float a = Vector3.Dot(Vector3.Cross(e, p[k] - p[i0]), rn);
                if (a * ba < 0 && MathF.Abs(a) > bq)
                {
                    bq = MathF.Abs(a);
                    i3 = k;
                }
            }
        m.Add(p[i0] - rn * (s[i0] * 0.5f), s[i0], idBase + i0);
        m.Add(p[i1] - rn * (s[i1] * 0.5f), s[i1], idBase + i1);
        if (i2 >= 0)
            m.Add(p[i2] - rn * (s[i2] * 0.5f), s[i2], idBase + i2);
        if (i3 >= 0)
            m.Add(p[i3] - rn * (s[i3] * 0.5f), s[i3], idBase + i3);
    }
}

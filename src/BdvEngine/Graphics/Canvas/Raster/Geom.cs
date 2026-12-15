using System.Numerics;

namespace BdvEngine.CanvasRaster;

/// <summary>Skia geometry helpers (SkGeometry.cpp ports, float math): conics, arcs, curve chopping/evaluation.</summary>
internal static class Geom
{
    public const float NearlyZero = 1f / (1 << 12);
    public const float Root2Over2 = 0.707106781f;
    public const int MaxConicToQuadPow2 = 5;

    public static bool NearlyZeroF(float v, float tol = NearlyZero) => MathF.Abs(v) <= tol;
    public static bool EqualsWithinTolerance(Vector2 a, Vector2 b, float tol = NearlyZero)
        => NearlyZeroF(a.X - b.X, tol) && NearlyZeroF(a.Y - b.Y, tol);
    public static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
    public static float Dot(Vector2 a, Vector2 b) => a.X * b.X + a.Y * b.Y;

    /// <summary>Skia setLength: false (and unchanged) when the vector is degenerate.</summary>
    public static bool SetLength(ref Vector2 v, float len)
    {
        double x = v.X, y = v.Y;
        double mag = Math.Sqrt(x * x + y * y);
        if (!(mag > 0) || !double.IsFinite(mag))
            return false;
        double s = len / mag;
        var r = new Vector2((float)(x * s), (float)(y * s));
        if (!float.IsFinite(r.X) || !float.IsFinite(r.Y) || (r.X == 0 && r.Y == 0))
            return false;
        v = r;
        return true;
    }

    public static bool ValidUnitDivide(float numer, float denom, out float ratio)
    {
        ratio = 0;
        if (numer < 0)
        {
            numer = -numer;
            denom = -denom;
        }
        if (denom == 0 || numer == 0 || numer >= denom)
            return false;
        float r = numer / denom;
        if (float.IsNaN(r) || r == 0)
            return false;
        ratio = r;
        return true;
    }

    public static int FindUnitQuadRoots(float A, float B, float C, Span<float> roots)
    {
        if (A == 0)
            return ValidUnitDivide(-C, B, out roots[0]) ? 1 : 0;
        double dr = (double)B * B - 4 * (double)A * C;
        if (dr < 0)
            return 0;
        float R = (float)Math.Sqrt(dr);
        if (!float.IsFinite(R))
            return 0;
        float Q = B < 0 ? -(B - R) / 2 : -(B + R) / 2;
        int n = 0;
        if (ValidUnitDivide(Q, A, out var r0))
            roots[n++] = r0;
        if (ValidUnitDivide(C, Q, out var r1))
            roots[n++] = r1;
        if (n == 2)
        {
            if (roots[0] > roots[1])
                (roots[0], roots[1]) = (roots[1], roots[0]);
            else if (roots[0] == roots[1])
                n = 1;
        }
        return n;
    }

    // ── quads ──────────────────────────────────────────────────────────────────

    public static Vector2 Lerp(Vector2 a, Vector2 b, float t) => a + (b - a) * t;

    public static void ChopQuadAt(ReadOnlySpan<Vector2> src, Span<Vector2> dst, float t)
    {
        Vector2 p0 = src[0], p1 = src[1], p2 = src[2];
        Vector2 p01 = Lerp(p0, p1, t), p12 = Lerp(p1, p2, t);
        dst[0] = p0;
        dst[1] = p01;
        dst[2] = Lerp(p01, p12, t);
        dst[3] = p12;
        dst[4] = p2;
    }

    private static bool IsNotMonotonic(float a, float b, float c)
    {
        float ab = a - b, bc = b - c;
        if (ab < 0)
            bc = -bc;
        return ab == 0 || bc < 0;
    }

    /// <summary>SkChopQuadAtYExtrema: returns number of chops (0/1); dst holds 3 or 5 points.</summary>
    public static int ChopQuadAtYExtrema(ReadOnlySpan<Vector2> src, Span<Vector2> dst)
    {
        float a = src[0].Y, b = src[1].Y, c = src[2].Y;
        if (IsNotMonotonic(a, b, c))
        {
            if (ValidUnitDivide(a - b, a - b - b + c, out var t))
            {
                ChopQuadAt(src, dst, t);
                float y = dst[2].Y;
                dst[1].Y = y;
                dst[3].Y = y;
                return 1;
            }
            b = MathF.Abs(a - b) < MathF.Abs(b - c) ? a : c;
        }
        dst[0] = new Vector2(src[0].X, a);
        dst[1] = new Vector2(src[1].X, b);
        dst[2] = new Vector2(src[2].X, c);
        return 0;
    }

    public static Vector2 EvalQuad(Vector2 p0, Vector2 p1, Vector2 p2, float t)
    {
        // SkQuadCoeff: (A t + B) t + C
        Vector2 A = p2 - 2 * p1 + p0, B = 2 * (p1 - p0);
        return (A * t + B) * t + p0;
    }

    public static Vector2 EvalQuadTangent(Vector2 p0, Vector2 p1, Vector2 p2, float t)
    {
        // The derivative equation is 2(b - a +(a - 2b +c)t). This returns a zero tangent vector when t is 0 or 1,
        // and the control point is equal to the end point. In this case, use the quad end points to compute the tangent.
        if ((t == 0 && p0 == p1) || (t == 1 && p1 == p2))
            return p2 - p0;
        Vector2 B = p1 - p0, A = p2 - p1 - B;
        Vector2 T = A * t + B;
        return T + T;
    }

    // ── cubics ─────────────────────────────────────────────────────────────────

    public static void ChopCubicAt(ReadOnlySpan<Vector2> src, Span<Vector2> dst, float t)
    {
        Vector2 p0 = src[0], p1 = src[1], p2 = src[2], p3 = src[3];
        Vector2 ab = Lerp(p0, p1, t), bc = Lerp(p1, p2, t), cd = Lerp(p2, p3, t);
        Vector2 abc = Lerp(ab, bc, t), bcd = Lerp(bc, cd, t);
        Vector2 abcd = Lerp(abc, bcd, t);
        dst[0] = p0;
        dst[1] = ab;
        dst[2] = abc;
        dst[3] = abcd;
        dst[4] = bcd;
        dst[5] = cd;
        dst[6] = p3;
    }

    public static int FindCubicExtrema(float a, float b, float c, float d, Span<float> t)
    {
        float A = d - a + 3 * (b - c), B = 2 * (a - b - b + c), C = b - a;
        return FindUnitQuadRoots(A, B, C, t);
    }

    /// <summary>SkChopCubicAtYExtrema: dst holds 4, 7 or 10 points; returns chop count.</summary>
    public static int ChopCubicAtYExtrema(ReadOnlySpan<Vector2> src, Span<Vector2> dst)
    {
        Span<float> tv = stackalloc float[2];
        int roots = FindCubicExtrema(src[0].Y, src[1].Y, src[2].Y, src[3].Y, tv);
        ChopCubicAtMany(src, dst, tv[..roots]);
        if (roots > 0)
        {
            float y = dst[3].Y;
            dst[2].Y = y;
            dst[4].Y = y;
            if (roots == 2)
            {
                y = dst[6].Y;
                dst[5].Y = y;
                dst[7].Y = y;
            }
        }
        return roots;
    }

    public static void ChopCubicAtMany(ReadOnlySpan<Vector2> src, Span<Vector2> dst, ReadOnlySpan<float> ts)
    {
        if (ts.Length == 0)
        {
            src[..4].CopyTo(dst);
            return;
        }
        Span<Vector2> cur = stackalloc Vector2[4];
        src[..4].CopyTo(cur);
        float lastT = 0;
        int o = 0;
        Span<Vector2> tmp = stackalloc Vector2[7];
        for (int i = 0; i < ts.Length; i++)
        {
            float t = i == 0 ? ts[0] : (ts[i] - lastT) / (1 - lastT);
            ChopCubicAt(cur, tmp, t);
            dst[o] = tmp[0];
            dst[o + 1] = tmp[1];
            dst[o + 2] = tmp[2];
            o += 3;
            cur[0] = tmp[3];
            cur[1] = tmp[4];
            cur[2] = tmp[5];
            cur[3] = tmp[6];
            lastT = ts[i];
        }
        dst[o] = cur[0];
        dst[o + 1] = cur[1];
        dst[o + 2] = cur[2];
        dst[o + 3] = cur[3];
    }

    public static Vector2 EvalCubic(ReadOnlySpan<Vector2> p, float t)
    {
        // SkCubicCoeff: ((A t + B) t + C) t + D
        Vector2 P0 = p[0], P1 = p[1], P2 = p[2], P3 = p[3];
        Vector2 A = P3 + 3 * (P1 - P2) - P0, B = 3 * (P2 - P1 - P1 + P0), C = 3 * (P1 - P0);
        return ((A * t + B) * t + C) * t + P0;
    }

    public static Vector2 EvalCubicTangent(ReadOnlySpan<Vector2> src, float t)
    {
        // The derivative equation returns a zero tangent vector when t is 0 or 1, and the adjacent control point
        // is equal to the end point. In this case, use the next control point or the end points to compute the tangent.
        if ((t == 0 && src[0] == src[1]) || (t == 1 && src[2] == src[3]))
        {
            Vector2 tan = t == 0 ? src[2] - src[0] : src[3] - src[1];
            if (tan.X == 0 && tan.Y == 0)
                tan = src[3] - src[0];
            return tan;
        }
        Vector2 P0 = src[0], P1 = src[1], P2 = src[2], P3 = src[3];
        Vector2 A = P3 + 3 * (P1 - P2) - P0, B = 2 * (P2 - P1 - P1 + P0), C = P1 - P0;
        return ((A * t + B) * t + C) * 3;   // SkQuadCoeff(A, B, C).eval(t) * 3
    }

    // ── conics ─────────────────────────────────────────────────────────────────

    public static Vector2 EvalConic(Vector2 p0, Vector2 p1, Vector2 p2, float w, float t)
    {
        // SkConicCoeff
        Vector2 P0 = p0, P1 = p1 * w, P2 = p2;
        Vector2 numerC = P0, numerA = P2 - 2 * P1 + P0, numerB = 2 * (P1 - P0);
        float denomA = 2 - 2 * w, denomB = 2 * (w - 1), denomC = 1;
        Vector2 numer = (numerA * t + numerB) * t + numerC;
        float denom = (denomA * t + denomB) * t + denomC;
        return numer / denom;
    }

    public static Vector2 EvalConicTangent(Vector2 p0, Vector2 p1, Vector2 p2, float w, float t)
    {
        if ((t == 0 && p0 == p1) || (t == 1 && p1 == p2))
            return p2 - p0;
        Vector2 P0 = p0, P1 = p1, P2 = p2, ww = new(w);
        Vector2 p20 = P2 - P0, p10 = P1 - P0;
        Vector2 C = ww * p10, A = ww * p20 - p20, B = p20 - C - C;
        return (A * t + B) * t + C;
    }

    public static void ChopConic(Vector2 p0, Vector2 p1, Vector2 p2, float w, Span<Vector2> d0, Span<Vector2> d1, out float wOut)
    {
        // SkConic::chop (Sk2s formulation): m = (p0 + 2·w·p1 + p2)·scale·½, q1 = (p0 + w·p1)·scale, q3 = (w·p1 + p2)·scale.
        // This operation order reproduces Chrome's float results bit for bit (it decides quad subdivision counts).
        float scale = 1f / (1f + w);
        Vector2 wp1 = new(w * p1.X, w * p1.Y);
        Vector2 m = new((p0.X + 2 * wp1.X + p2.X) * scale * 0.5f, (p0.Y + 2 * wp1.Y + p2.Y) * scale * 0.5f);
        d0[0] = p0;
        d0[1] = new Vector2((p0.X + wp1.X) * scale, (p0.Y + wp1.Y) * scale);
        d0[2] = m;
        d1[0] = m;
        d1[1] = new Vector2((wp1.X + p2.X) * scale, (wp1.Y + p2.Y) * scale);
        d1[2] = p2;
        wOut = MathF.Sqrt(0.5f + w * 0.5f);
    }

    public static int ConicQuadPow2(Vector2 p0, Vector2 p1, Vector2 p2, float w, float tol)
    {
        if (tol < 0 || !float.IsFinite(tol))
            return 0;
        float a = w - 1;
        float k = a / (4 * (2 + a));
        float x = k * (p0.X - 2 * p1.X + p2.X);
        float y = k * (p0.Y - 2 * p1.Y + p2.Y);
        float error = MathF.Sqrt(x * x + y * y);
        int pow2;
        for (pow2 = 0; pow2 < MaxConicToQuadPow2; ++pow2)
        {
            if (error <= tol)
                break;
            error *= 0.25f;
        }
        return pow2;
    }

    private static bool Between(float a, float b, float c) => (a - b) * (c - b) <= 0;

    private static int Subdivide(Vector2 p0, Vector2 p1, Vector2 p2, float w, Span<Vector2> pts, int o, int level)
    {
        if (level == 0)
        {
            pts[o] = p1;
            pts[o + 1] = p2;
            return o + 2;
        }
        Span<Vector2> a = stackalloc Vector2[3], b = stackalloc Vector2[3];
        ChopConic(p0, p1, p2, w, a, b, out float nw);
        float startY = p0.Y, endY = p2.Y;
        if (Between(startY, p1.Y, endY))
        {
            float midY = a[2].Y;
            if (!Between(startY, midY, endY))
            {
                float closerY = MathF.Abs(midY - startY) < MathF.Abs(midY - endY) ? startY : endY;
                a[2].Y = b[0].Y = closerY;
            }
            if (!Between(startY, a[1].Y, a[2].Y))
                a[1].Y = startY;
            if (!Between(b[0].Y, b[1].Y, endY))
                b[1].Y = endY;
        }
        --level;
        o = Subdivide(a[0], a[1], a[2], nw, pts, o, level);
        return Subdivide(b[0], b[1], b[2], nw, pts, o, level);
    }

    /// <summary>SkAutoConicToQuads::computeQuads → points (1 + 2·n) into <paramref name="dst"/>; returns quad count n.</summary>
    public static int ConicToQuads(Vector2 p0, Vector2 p1, Vector2 p2, float w, float tol, Span<Vector2> dst)
    {
        int pow2 = ConicQuadPow2(p0, p1, p2, w, tol);
        dst[0] = p0;
        if (pow2 == MaxConicToQuadPow2)
        {
            Span<Vector2> a = stackalloc Vector2[3], b = stackalloc Vector2[3];
            ChopConic(p0, p1, p2, w, a, b, out _);
            if (EqualsWithinTolerance(a[1], a[2]) && EqualsWithinTolerance(b[0], b[1]))
            {
                dst[1] = dst[2] = dst[3] = a[1];
                dst[4] = b[2];
                return 2;
            }
        }
        Subdivide(p0, p1, p2, w, dst, 1, pow2);
        int quadCount = 1 << pow2, ptCount = 2 * quadCount + 1;
        for (int i = 0; i < ptCount; i++)
            if (!float.IsFinite(dst[i].X) || !float.IsFinite(dst[i].Y))
            {
                for (int j = 1; j < ptCount - 1; j++)
                    dst[j] = p1;
                break;
            }
        return quadCount;
    }

    // ── arcs (SkConic::BuildUnitArc) ───────────────────────────────────────────

    public struct Conic
    {
        public Vector2 P0, P1, P2; public float W;
    }

    private static readonly Vector2[] QuadrantPts =
    {
        new(1, 0), new(1, 1), new(0, 1), new(-1, 1), new(-1, 0), new(-1, -1), new(0, -1), new(1, -1),
    };

    /// <summary>Conics for the unit arc from uStart to uStop (cw = positive sweep in y-down space), mapped by
    /// (scale sx,sy; then translate tx,ty) — Skia's build_arc_conics. Returns count (0 = degenerate).</summary>
    public static int BuildUnitArc(Vector2 uStart, Vector2 uStop, bool ccw, float m00, float m01, float m10, float m11, float tx, float ty, Span<Conic> dst)
    {
        float x = Dot(uStart, uStop);
        float y = Cross(uStart, uStop);
        float absY = MathF.Abs(y);
        if (absY <= NearlyZero && x > 0 && ((y >= 0 && !ccw) || (y <= 0 && ccw)))
            return 0;
        if (ccw)
            y = -y;
        int quadrant = 0;
        if (y == 0)
            quadrant = 2;
        else if (x == 0)
            quadrant = y > 0 ? 1 : 3;
        else
        {
            if (y < 0)
                quadrant += 2;
            if ((x < 0) != (y < 0))
                quadrant += 1;
        }
        int count = quadrant;
        for (int i = 0; i < count; i++)
            dst[i] = new Conic { P0 = QuadrantPts[i * 2], P1 = QuadrantPts[i * 2 + 1], P2 = QuadrantPts[(i * 2 + 2) & 7], W = Root2Over2 };
        var finalP = new Vector2(x, y);
        var lastQ = QuadrantPts[(quadrant * 2) & 7];
        float dot = Dot(lastQ, finalP);
        if (dot < 1)
        {
            var offCurve = new Vector2(lastQ.X + x, lastQ.Y + y);
            float cosThetaOver2 = MathF.Sqrt((1 + dot) / 2);
            SetLength(ref offCurve, 1f / cosThetaOver2);
            if (!EqualsWithinTolerance(lastQ, offCurve))
            {
                dst[count] = new Conic { P0 = lastQ, P1 = offCurve, P2 = finalP, W = cosThetaOver2 };
                count++;
            }
        }
        // rotation to uStart (setSinCos), y flip for ccw (preScale), then the user matrix.
        float sin = uStart.Y, cos = uStart.X, flip = ccw ? -1 : 1;
        for (int i = 0; i < count; i++)
        {
            ref var c = ref dst[i];
            c.P0 = Map(c.P0);
            c.P1 = Map(c.P1);
            c.P2 = Map(c.P2);
        }
        return count;

        Vector2 Map(Vector2 p)
        {
            float px = p.X, py = p.Y * flip;
            float rx = cos * px - sin * py, ry = sin * px + cos * py;
            return new Vector2(m00 * rx + m01 * ry + tx, m10 * rx + m11 * ry + ty);
        }
    }

    public static float SinSnapToZero(float rad)
    {
        float v = MathF.Sin(rad);
        return NearlyZeroF(v) ? 0f : v;
    }
    public static float CosSnapToZero(float rad)
    {
        float v = MathF.Cos(rad);
        return NearlyZeroF(v) ? 0f : v;
    }
    public static float DegToRad(float d) => d * (MathF.PI / 180f);
    public static float RadToDeg(float r) => r * (180f / MathF.PI);
}

using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine.CanvasRaster;

internal enum Verb : byte
{
    Move, Line, Quad, Conic, Cubic, Close
}

/// <summary>
/// Float path storage with Skia's <c>SkPath</c> semantics (verbs, points, conic weights, last-move tracking,
/// implicit move-to after close). Coordinates are float like Skia's, so arcs/conics come out bit-compatible.
/// </summary>
internal sealed class PathData
{
    public Verb[] Verbs = new Verb[16];
    public Vector2[] Pts = new Vector2[32];
    public float[] Weights = new float[8];
    public int VerbCount, PtCount, WeightCount;
    /// <summary>Index of the last move-to point; negative (~index) after a close (Skia's fLastMoveToIndex).</summary>
    public int LastMoveIndex = -1;

    public bool IsEmpty => VerbCount == 0;
    public bool HasCurrentPoint => PtCount > 0;
    public Vector2 LastPoint => Pts[PtCount - 1];

    public void Reset()
    {
        VerbCount = PtCount = WeightCount = 0;
        LastMoveIndex = -1;
    }

    public void CopyFrom(PathData o)
    {
        EnsureVerbs(o.VerbCount);
        EnsurePts(o.PtCount);
        EnsureWeights(o.WeightCount);
        Array.Copy(o.Verbs, Verbs, o.VerbCount);
        Array.Copy(o.Pts, Pts, o.PtCount);
        Array.Copy(o.Weights, Weights, o.WeightCount);
        VerbCount = o.VerbCount;
        PtCount = o.PtCount;
        WeightCount = o.WeightCount;
        LastMoveIndex = o.LastMoveIndex;
    }

    public PathData Clone()
    {
        var p = new PathData();
        p.CopyFrom(this);
        return p;
    }

    private void EnsureVerbs(int n)
    {
        if (n > Verbs.Length)
            Array.Resize(ref Verbs, Math.Max(n, Verbs.Length * 2));
    }
    private void EnsurePts(int n)
    {
        if (n > Pts.Length)
            Array.Resize(ref Pts, Math.Max(n, Pts.Length * 2));
    }
    private void EnsureWeights(int n)
    {
        if (n > Weights.Length)
            Array.Resize(ref Weights, Math.Max(n, Weights.Length * 2));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddVerb(Verb v)
    {
        EnsureVerbs(VerbCount + 1);
        Verbs[VerbCount++] = v;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddPt(Vector2 p)
    {
        EnsurePts(PtCount + 1);
        Pts[PtCount++] = p;
    }

    private void InjectMoveToIfNeeded()
    {
        if (LastMoveIndex < 0)
        {
            Vector2 p = VerbCount == 0 ? Vector2.Zero : Pts[~LastMoveIndex];
            MoveTo(p);
        }
    }

    public void MoveTo(Vector2 p)
    {
        LastMoveIndex = PtCount;
        AddVerb(Verb.Move);
        AddPt(p);
    }

    public void LineTo(Vector2 p)
    {
        InjectMoveToIfNeeded();
        AddVerb(Verb.Line);
        AddPt(p);
    }
    public void QuadTo(Vector2 c, Vector2 p)
    {
        InjectMoveToIfNeeded();
        AddVerb(Verb.Quad);
        AddPt(c);
        AddPt(p);
    }
    public void CubicTo(Vector2 c1, Vector2 c2, Vector2 p)
    {
        InjectMoveToIfNeeded();
        AddVerb(Verb.Cubic);
        AddPt(c1);
        AddPt(c2);
        AddPt(p);
    }

    public void ConicTo(Vector2 c, Vector2 p, float w)
    {
        if (!(w > 0))
        {
            LineTo(p);
            return;
        }
        if (float.IsInfinity(w))
        {
            LineTo(c);
            LineTo(p);
            return;
        }
        if (w == 1)
        {
            QuadTo(c, p);
            return;
        }
        InjectMoveToIfNeeded();
        AddVerb(Verb.Conic);
        AddPt(c);
        AddPt(p);
        EnsureWeights(WeightCount + 1);
        Weights[WeightCount++] = w;
    }

    public void Close()
    {
        if (VerbCount > 0)
        {
            switch (Verbs[VerbCount - 1])
            {
                case Verb.Line:
                case Verb.Quad:
                case Verb.Conic:
                case Verb.Cubic:
                case Verb.Move:
                    AddVerb(Verb.Close);
                    break;
                case Verb.Close:
                    break;
            }
        }
        if (LastMoveIndex >= 0)
            LastMoveIndex = ~LastMoveIndex;
    }

    /// <summary>Skia <c>setLastPt</c>.</summary>
    public void SetLastPt(Vector2 p)
    {
        if (PtCount == 0)
            MoveTo(p);
        else
            Pts[PtCount - 1] = p;
    }

    public void Transform(in Affine m)
    {
        if (m.IsIdentity)
            return;
        for (int i = 0; i < PtCount; i++)
            Pts[i] = m.MapF(Pts[i]);
    }

    /// <summary>Append <paramref name="src"/> (optionally transformed) as new contours (Skia addPath, append mode).</summary>
    public void AddPath(PathData src, in Affine m)
    {
        int pi = 0, wi = 0;
        bool identity = m.IsIdentity;
        var mm = m;
        Vector2 P(Vector2 v) => identity ? v : mm.MapF(v);
        for (int i = 0; i < src.VerbCount; i++)
        {
            switch (src.Verbs[i])
            {
                case Verb.Move:
                    MoveTo(P(src.Pts[pi++]));
                    break;
                case Verb.Line:
                    LineTo(P(src.Pts[pi++]));
                    break;
                case Verb.Quad:
                    QuadTo(P(src.Pts[pi]), P(src.Pts[pi + 1]));
                    pi += 2;
                    break;
                case Verb.Conic:
                    ConicTo(P(src.Pts[pi]), P(src.Pts[pi + 1]), src.Weights[wi++]);
                    pi += 2;
                    break;
                case Verb.Cubic:
                    CubicTo(P(src.Pts[pi]), P(src.Pts[pi + 1]), P(src.Pts[pi + 2]));
                    pi += 3;
                    break;
                case Verb.Close:
                    Close();
                    break;
            }
        }
    }

    /// <summary>Reverse-append the contour in <paramref name="src"/> (Skia reversePathTo: no leading move; src has one contour).</summary>
    public void ReversePathTo(PathData src)
    {
        if (src.VerbCount == 0)
            return;
        int pi = src.PtCount - 1, wi = src.WeightCount - 1;
        for (int v = src.VerbCount - 1; v > 0; v--)
        {
            switch (src.Verbs[v])
            {
                case Verb.Line:
                    LineTo(src.Pts[pi - 1]);
                    pi -= 1;
                    break;
                case Verb.Quad:
                    QuadTo(src.Pts[pi - 1], src.Pts[pi - 2]);
                    pi -= 2;
                    break;
                case Verb.Conic:
                    ConicTo(src.Pts[pi - 1], src.Pts[pi - 2], src.Weights[wi--]);
                    pi -= 2;
                    break;
                case Verb.Cubic:
                    CubicTo(src.Pts[pi - 1], src.Pts[pi - 2], src.Pts[pi - 3]);
                    pi -= 3;
                    break;
                default:
                    break;
            }
        }
    }

    /// <summary>Control-point bounds (Skia getBounds).</summary>
    public (float l, float t, float r, float b) Bounds()
    {
        if (PtCount == 0)
            return (0, 0, 0, 0);
        float l = Pts[0].X, t = Pts[0].Y, r = l, b = t;
        for (int i = 1; i < PtCount; i++)
        {
            var p = Pts[i];
            if (p.X < l)
                l = p.X;
            if (p.X > r)
                r = p.X;
            if (p.Y < t)
                t = p.Y;
            if (p.Y > b)
                b = p.Y;
        }
        return (l, t, r, b);
    }

    public bool IsFinite()
    {
        for (int i = 0; i < PtCount; i++)
        if (!float.IsFinite(Pts[i].X) || !float.IsFinite(Pts[i].Y))
            return false;
        return true;
    }

    /// <summary>True when the path is a single axis-aligned closed rectangle (moveTo + 3/4 lineTos [+ close]).</summary>
    public bool IsRect(out float l, out float t, out float r, out float b)
    {
        l = t = r = b = 0;
        if (VerbCount < 4 || Verbs[0] != Verb.Move)
            return false;
        int lines = 0;
        bool closed = false;
        for (int i = 1; i < VerbCount; i++)
        {
            if (Verbs[i] == Verb.Line)
            {
                if (closed)
                    return false;
                lines++;
            }
            else if (Verbs[i] == Verb.Close)
            {
                if (closed)
                    return false;
                closed = true;
            }
            else
                return false;
        }
        if (lines < 3 || lines > 4)
            return false;
        if (!closed && lines == 3)
            return false;
        Span<Vector2> q = stackalloc Vector2[4];
        for (int i = 0; i < 4; i++)
            q[i] = Pts[i];
        if (lines == 4 && Pts[4] != Pts[0])
            return false;
        for (int i = 0; i < 4; i++)
        {
            var a = q[i];
            var c = q[(i + 1) & 3];
            if (a.X != c.X && a.Y != c.Y)
                return false;
            if (a == c)
                return false;
        }
        // alternate horizontal / vertical
        bool h0 = q[0].Y == q[1].Y;
        for (int i = 1; i < 4; i++)
        {
            bool hi = q[i].Y == q[(i + 1) & 3].Y;
            if (hi == h0 == ((i & 1) == 1))
                return false;
        }
        l = MathF.Min(MathF.Min(q[0].X, q[1].X), q[2].X);
        r = MathF.Max(MathF.Max(q[0].X, q[1].X), q[2].X);
        t = MathF.Min(MathF.Min(q[0].Y, q[1].Y), q[2].Y);
        b = MathF.Max(MathF.Max(q[0].Y, q[1].Y), q[2].Y);
        return true;
    }
}

/// <summary>2D affine transform in canvas/DOMMatrix order: x' = a·x + c·y + e, y' = b·x + d·y + f.</summary>
internal readonly struct Affine : IEquatable<Affine>
{
    public readonly double A, B, C, D, E, F;
    /// <summary>Field-wise equality (ValueType.Equals would box and reflect on every translate / scale).</summary>
    public bool Equals(Affine o) => A.Equals(o.A) && B.Equals(o.B) && C.Equals(o.C) && D.Equals(o.D) && E.Equals(o.E) && F.Equals(o.F);
    public override bool Equals(object? obj) => obj is Affine o && Equals(o);
    public override int GetHashCode() => HashCode.Combine(A, B, C, D, E, F);
    public Affine(double a, double b, double c, double d, double e, double f)
    {
        A = a;
        B = b;
        C = c;
        D = d;
        E = e;
        F = f;
    }
    public static readonly Affine Identity = new(1, 0, 0, 1, 0, 0);
    public bool IsIdentity => A == 1 && B == 0 && C == 0 && D == 1 && E == 0 && F == 0;
    public bool IsTranslate => A == 1 && B == 0 && C == 0 && D == 1;
    public bool IsScaleTranslate => B == 0 && C == 0;
    public double Det => A * D - B * C;
    public bool IsInvertible => Det != 0 && double.IsFinite(Det);

    /// <summary>this × m (apply m first, then this) — canvas <c>transform()</c> semantics.</summary>
    public Affine Multiply(in Affine m) => new(
        A * m.A + C * m.B, B * m.A + D * m.B,
        A * m.C + C * m.D, B * m.C + D * m.D,
        A * m.E + C * m.F + E, B * m.E + D * m.F + F);

    public Affine Invert()
    {
        double det = Det;
        if (det == 0 || !double.IsFinite(det))
            return Identity;
        double id = 1 / det;
        return new Affine(D * id, -B * id, -C * id, A * id, (C * F - D * E) * id, (B * E - A * F) * id);
    }

    public Vector2 MapF(Vector2 p)
    {
        // float math like SkMatrix::mapPoints
        float a = (float)A, b = (float)B, c = (float)C, d = (float)D, e = (float)E, f = (float)F;
        return new Vector2(a * p.X + c * p.Y + e, b * p.X + d * p.Y + f);
    }
    public (double x, double y) Map(double x, double y) => (A * x + C * y + E, B * x + D * y + F);
    public (double x, double y) MapVector(double x, double y) => (A * x + C * y, B * x + D * y);
}

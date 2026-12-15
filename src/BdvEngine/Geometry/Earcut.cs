namespace BdvEngine;

/// <summary>
/// Polygon triangulation with holes — a faithful port of mapbox/earcut (v2.2.4, ISC licence), the
/// same triangulator three.js uses. Handles concave outlines, any number of holes, collinear and
/// duplicate points, and degrades gracefully (rather than failing) on self-intersections.
/// Most callers want <see cref="ShapeUtils.TriangulateShape"/> or <see cref="Geometry.ShapeFill(Shape, int)"/>.
/// </summary>
public static class Earcut
{
    private sealed class Node
    {
        public int I;              // vertex index
        public double X, Y;
        public Node Prev = null!, Next = null!;
        public int Z;
        public Node? PrevZ, NextZ;
        public bool Steiner;
        public Node(int i, double x, double y)
        {
            I = i;
            X = x;
            Y = y;
        }
    }

    /// <summary>
    /// Triangulate a flat array of 2D coordinates [x0,y0, x1,y1, ...] where the outer ring comes first
    /// and each hole starts at the vertex index in <paramref name="holeIndices"/>. Returns vertex
    /// index triples.
    /// </summary>
    public static List<int> Triangulate(ReadOnlySpan<double> data, ReadOnlySpan<int> holeIndices = default)
    {
        const int dim = 2;
        var arr = data.ToArray();
        bool hasHoles = holeIndices.Length > 0;
        int outerLen = hasHoles ? holeIndices[0] * dim : arr.Length;
        var outer = LinkedList(arr, 0, outerLen, true);
        var tris = new List<int>();
        if (outer == null || outer.Next == outer.Prev)
            return tris;

        if (hasHoles)
            outer = EliminateHoles(arr, holeIndices.ToArray(), outer);

        double minX = 0, minY = 0, invSize = 0;
        if (arr.Length > 80 * dim)
        {
            minX = double.MaxValue;
            minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            for (int i = 0; i < outerLen; i += dim)
            {
                double x = arr[i], y = arr[i + 1];
                if (x < minX)
                    minX = x;
                if (y < minY)
                    minY = y;
                if (x > maxX)
                    maxX = x;
                if (y > maxY)
                    maxY = y;
            }
            invSize = Math.Max(maxX - minX, maxY - minY);
            invSize = invSize != 0 ? 32767 / invSize : 0;
        }
        EarcutLinked(outer, tris, minX, minY, invSize, 0);
        return tris;
    }

    private static Node? LinkedList(double[] data, int start, int end, bool clockwise)
    {
        Node? last = null;
        if (clockwise == (SignedArea(data, start, end) > 0))
            for (int i = start; i < end; i += 2)
                last = InsertNode(i / 2, data[i], data[i + 1], last);
        else
            for (int i = end - 2; i >= start; i -= 2)
                last = InsertNode(i / 2, data[i], data[i + 1], last);

        if (last != null && EqualsP(last, last.Next))
        {
            RemoveNode(last);
            last = last.Next;
        }
        return last;
    }

    private static Node? FilterPoints(Node? start, Node? end = null)
    {
        if (start == null)
            return start;
        end ??= start;
        var p = start;
        bool again;
        do
        {
            again = false;
            if (!p.Steiner && (EqualsP(p, p.Next) || Area(p.Prev, p, p.Next) == 0))
            {
                RemoveNode(p);
                p = end = p.Prev;
                if (p == p.Next)
                    break;
                again = true;
            }
            else
                p = p.Next;
        } while (again || p != end);
        return end;
    }

    private static void EarcutLinked(Node? ear, List<int> tris, double minX, double minY, double invSize, int pass)
    {
        if (ear == null)
            return;
        if (pass == 0 && invSize != 0)
            IndexCurve(ear, minX, minY, invSize);
        var stop = ear;
        while (ear.Prev != ear.Next)
        {
            var prev = ear.Prev;
            var next = ear.Next;
            if (invSize != 0 ? IsEarHashed(ear, minX, minY, invSize) : IsEar(ear))
            {
                tris.Add(prev.I);
                tris.Add(ear.I);
                tris.Add(next.I);
                RemoveNode(ear);
                ear = next.Next;
                stop = next.Next;
                continue;
            }
            ear = next;
            if (ear == stop)
            {
                if (pass == 0)
                    EarcutLinked(FilterPoints(ear), tris, minX, minY, invSize, 1);
                else if (pass == 1)
                {
                    var cured = CureLocalIntersections(FilterPoints(ear)!, tris);
                    EarcutLinked(cured, tris, minX, minY, invSize, 2);
                }
                else if (pass == 2)
                    SplitEarcut(ear, tris, minX, minY, invSize);
                break;
            }
        }
    }

    private static bool IsEar(Node ear)
    {
        Node a = ear.Prev, b = ear, c = ear.Next;
        if (Area(a, b, c) >= 0)
            return false;
        double ax = a.X, bx = b.X, cx = c.X, ay = a.Y, by = b.Y, cy = c.Y;
        double x0 = Math.Min(ax, Math.Min(bx, cx)), y0 = Math.Min(ay, Math.Min(by, cy));
        double x1 = Math.Max(ax, Math.Max(bx, cx)), y1 = Math.Max(ay, Math.Max(by, cy));
        var p = c.Next;
        while (p != a)
        {
            if (p.X >= x0 && p.X <= x1 && p.Y >= y0 && p.Y <= y1 &&
                PointInTriangle(ax, ay, bx, by, cx, cy, p.X, p.Y) && Area(p.Prev, p, p.Next) >= 0)
                return false;
            p = p.Next;
        }
        return true;
    }

    private static bool IsEarHashed(Node ear, double minX, double minY, double invSize)
    {
        Node a = ear.Prev, b = ear, c = ear.Next;
        if (Area(a, b, c) >= 0)
            return false;
        double ax = a.X, bx = b.X, cx = c.X, ay = a.Y, by = b.Y, cy = c.Y;
        double x0 = Math.Min(ax, Math.Min(bx, cx)), y0 = Math.Min(ay, Math.Min(by, cy));
        double x1 = Math.Max(ax, Math.Max(bx, cx)), y1 = Math.Max(ay, Math.Max(by, cy));
        int minZ = ZOrder(x0, y0, minX, minY, invSize), maxZ = ZOrder(x1, y1, minX, minY, invSize);
        Node? p = ear.PrevZ, n = ear.NextZ;
        while (p != null && p.Z >= minZ && n != null && n.Z <= maxZ)
        {
            if (Blocks(p))
                return false;
            p = p.PrevZ;
            if (Blocks(n))
                return false;
            n = n.NextZ;
        }
        while (p != null && p.Z >= minZ)
        {
            if (Blocks(p))
                return false;
            p = p.PrevZ;
        }
        while (n != null && n.Z <= maxZ)
        {
            if (Blocks(n))
                return false;
            n = n.NextZ;
        }
        return true;

        bool Blocks(Node q) => q.X >= x0 && q.X <= x1 && q.Y >= y0 && q.Y <= y1 && q != a && q != c &&
                               PointInTriangle(ax, ay, bx, by, cx, cy, q.X, q.Y) && Area(q.Prev, q, q.Next) >= 0;
    }

    private static Node? CureLocalIntersections(Node start, List<int> tris)
    {
        var p = start;
        do
        {
            Node a = p.Prev, b = p.Next.Next;
            if (!EqualsP(a, b) && Intersects(a, p, p.Next, b) && LocallyInside(a, b) && LocallyInside(b, a))
            {
                tris.Add(a.I);
                tris.Add(p.I);
                tris.Add(b.I);
                RemoveNode(p);
                RemoveNode(p.Next);
                p = start = b;
            }
            p = p.Next;
        } while (p != start);
        return FilterPoints(p);
    }

    private static void SplitEarcut(Node start, List<int> tris, double minX, double minY, double invSize)
    {
        var a = start;
        do
        {
            var b = a.Next.Next;
            while (b != a.Prev)
            {
                if (a.I != b.I && IsValidDiagonal(a, b))
                {
                    var c = SplitPolygon(a, b);
                    var fa = FilterPoints(a, a.Next);
                    var fc = FilterPoints(c, c.Next);
                    EarcutLinked(fa, tris, minX, minY, invSize, 0);
                    EarcutLinked(fc, tris, minX, minY, invSize, 0);
                    return;
                }
                b = b.Next;
            }
            a = a.Next;
        } while (a != start);
    }

    private static Node EliminateHoles(double[] data, int[] holeIndices, Node outer)
    {
        var queue = new List<Node>();
        for (int i = 0; i < holeIndices.Length; i++)
        {
            int start = holeIndices[i] * 2;
            int end = i < holeIndices.Length - 1 ? holeIndices[i + 1] * 2 : data.Length;
            var list = LinkedList(data, start, end, false);
            if (list == null)
                continue;
            if (list == list.Next)
                list.Steiner = true;
            queue.Add(GetLeftmost(list));
        }
        queue.Sort((a, b) => a.X.CompareTo(b.X));
        foreach (var h in queue)
            outer = EliminateHole(h, outer);
        return outer;
    }

    private static Node EliminateHole(Node hole, Node outer)
    {
        var bridge = FindHoleBridge(hole, outer);
        if (bridge == null)
            return outer;
        var bridgeReverse = SplitPolygon(bridge, hole);
        var filtered = FilterPoints(bridge, bridge.Next);
        FilterPoints(bridgeReverse, bridgeReverse.Next);
        return outer == bridge ? filtered! : outer;
    }

    private static Node? FindHoleBridge(Node hole, Node outer)
    {
        var p = outer;
        double hx = hole.X, hy = hole.Y, qx = double.NegativeInfinity;
        Node? m = null;
        do
        {
            if (hy <= p.Y && hy >= p.Next.Y && p.Next.Y != p.Y)
            {
                double x = p.X + (hy - p.Y) * (p.Next.X - p.X) / (p.Next.Y - p.Y);
                if (x <= hx && x > qx)
                {
                    qx = x;
                    m = p.X < p.Next.X ? p : p.Next;
                    if (x == hx)
                        return m;
                }
            }
            p = p.Next;
        } while (p != outer);
        if (m == null)
            return null;

        var stop = m;
        double mx = m.X, my = m.Y, tanMin = double.PositiveInfinity;
        p = m;
        do
        {
            if (hx >= p.X && p.X >= mx && hx != p.X &&
                PointInTriangle(hy < my ? hx : qx, hy, mx, my, hy < my ? qx : hx, hy, p.X, p.Y))
            {
                double tan = Math.Abs(hy - p.Y) / (hx - p.X);
                if (LocallyInside(p, hole) &&
                    (tan < tanMin || (tan == tanMin && (p.X > m.X || (p.X == m.X && SectorContainsPoint(m, p))))))
                {
                    m = p;
                    tanMin = tan;
                }
            }
            p = p.Next;
        } while (p != stop);
        return m;
    }

    private static bool SectorContainsPoint(Node m, Node p) => Area(m.Prev, m, p.Prev) < 0 && Area(p.Next, m, m.Next) < 0;

    private static void IndexCurve(Node start, double minX, double minY, double invSize)
    {
        var p = start;
        do
        {
            if (p.Z == 0)
                p.Z = ZOrder(p.X, p.Y, minX, minY, invSize);
            p.PrevZ = p.Prev;
            p.NextZ = p.Next;
            p = p.Next;
        } while (p != start);
        p.PrevZ!.NextZ = null;
        p.PrevZ = null;
        SortLinked(p);
    }

    private static Node? SortLinked(Node? list)
    {
        int inSize = 1, numMerges;
        do
        {
            var p = list;
            list = null;
            Node? tail = null;
            numMerges = 0;
            while (p != null)
            {
                numMerges++;
                var q = p;
                int pSize = 0;
                for (int i = 0; i < inSize; i++)
                {
                    pSize++;
                    q = q.NextZ;
                    if (q == null)
                        break;
                }
                int qSize = inSize;
                while (pSize > 0 || (qSize > 0 && q != null))
                {
                    Node e;
                    if (pSize != 0 && (qSize == 0 || q == null || p!.Z <= q.Z))
                    {
                        e = p!;
                        p = p!.NextZ;
                        pSize--;
                    }
                    else
                    {
                        e = q!;
                        q = q!.NextZ;
                        qSize--;
                    }
                    if (tail != null)
                        tail.NextZ = e;
                    else
                        list = e;
                    e.PrevZ = tail;
                    tail = e;
                }
                p = q;
            }
            if (tail != null)
                tail.NextZ = null;
            inSize *= 2;
        } while (numMerges > 1);
        return list;
    }

    private static int ZOrder(double xd, double yd, double minX, double minY, double invSize)
    {
        int x = (int)((xd - minX) * invSize), y = (int)((yd - minY) * invSize);
        x = (x | (x << 8)) & 0x00FF00FF;
        x = (x | (x << 4)) & 0x0F0F0F0F;
        x = (x | (x << 2)) & 0x33333333;
        x = (x | (x << 1)) & 0x55555555;
        y = (y | (y << 8)) & 0x00FF00FF;
        y = (y | (y << 4)) & 0x0F0F0F0F;
        y = (y | (y << 2)) & 0x33333333;
        y = (y | (y << 1)) & 0x55555555;
        return x | (y << 1);
    }

    private static Node GetLeftmost(Node start)
    {
        Node p = start, left = start;
        do
        {
            if (p.X < left.X || (p.X == left.X && p.Y < left.Y))
                left = p;
            p = p.Next;
        } while (p != start);
        return left;
    }

    private static bool PointInTriangle(double ax, double ay, double bx, double by, double cx, double cy, double px, double py)
        => (cx - px) * (ay - py) >= (ax - px) * (cy - py) &&
           (ax - px) * (by - py) >= (bx - px) * (ay - py) &&
           (bx - px) * (cy - py) >= (cx - px) * (by - py);

    private static bool IsValidDiagonal(Node a, Node b)
        => a.Next.I != b.I && a.Prev.I != b.I && !IntersectsPolygon(a, b) &&
           (LocallyInside(a, b) && LocallyInside(b, a) && MiddleInside(a, b) &&
            (Area(a.Prev, a, b.Prev) != 0 || Area(a, b.Prev, b) != 0) ||
            EqualsP(a, b) && Area(a.Prev, a, a.Next) > 0 && Area(b.Prev, b, b.Next) > 0);

    private static double Area(Node p, Node q, Node r) => (q.Y - p.Y) * (r.X - q.X) - (q.X - p.X) * (r.Y - q.Y);

    private static bool EqualsP(Node a, Node b) => a.X == b.X && a.Y == b.Y;

    private static bool Intersects(Node p1, Node q1, Node p2, Node q2)
    {
        int o1 = Sign(Area(p1, q1, p2)), o2 = Sign(Area(p1, q1, q2)), o3 = Sign(Area(p2, q2, p1)), o4 = Sign(Area(p2, q2, q1));
        if (o1 != o2 && o3 != o4)
            return true;
        if (o1 == 0 && OnSegment(p1, p2, q1))
            return true;
        if (o2 == 0 && OnSegment(p1, q2, q1))
            return true;
        if (o3 == 0 && OnSegment(p2, p1, q2))
            return true;
        if (o4 == 0 && OnSegment(p2, q1, q2))
            return true;
        return false;
    }

    private static bool OnSegment(Node p, Node q, Node r)
        => q.X <= Math.Max(p.X, r.X) && q.X >= Math.Min(p.X, r.X) && q.Y <= Math.Max(p.Y, r.Y) && q.Y >= Math.Min(p.Y, r.Y);

    private static int Sign(double v) => v > 0 ? 1 : v < 0 ? -1 : 0;

    private static bool IntersectsPolygon(Node a, Node b)
    {
        var p = a;
        do
        {
            if (p.I != a.I && p.Next.I != a.I && p.I != b.I && p.Next.I != b.I && Intersects(p, p.Next, a, b))
                return true;
            p = p.Next;
        } while (p != a);
        return false;
    }

    private static bool LocallyInside(Node a, Node b)
        => Area(a.Prev, a, a.Next) < 0
            ? Area(a, b, a.Next) >= 0 && Area(a, a.Prev, b) >= 0
            : Area(a, b, a.Prev) < 0 || Area(a, a.Next, b) < 0;

    private static bool MiddleInside(Node a, Node b)
    {
        var p = a;
        bool inside = false;
        double px = (a.X + b.X) / 2, py = (a.Y + b.Y) / 2;
        do
        {
            if (((p.Y > py) != (p.Next.Y > py)) && p.Next.Y != p.Y &&
                px < (p.Next.X - p.X) * (py - p.Y) / (p.Next.Y - p.Y) + p.X)
                inside = !inside;
            p = p.Next;
        } while (p != a);
        return inside;
    }

    private static Node SplitPolygon(Node a, Node b)
    {
        var a2 = new Node(a.I, a.X, a.Y);
        var b2 = new Node(b.I, b.X, b.Y);
        var an = a.Next;
        var bp = b.Prev;
        a.Next = b;
        b.Prev = a;
        a2.Next = an;
        an.Prev = a2;
        b2.Next = a2;
        a2.Prev = b2;
        bp.Next = b2;
        b2.Prev = bp;
        return b2;
    }

    private static Node InsertNode(int i, double x, double y, Node? last)
    {
        var p = new Node(i, x, y);
        if (last == null)
        {
            p.Prev = p;
            p.Next = p;
        }
        else
        {
            p.Next = last.Next;
            p.Prev = last;
            last.Next.Prev = p;
            last.Next = p;
        }
        return p;
    }

    private static void RemoveNode(Node p)
    {
        p.Next.Prev = p.Prev;
        p.Prev.Next = p.Next;
        if (p.PrevZ != null)
            p.PrevZ.NextZ = p.NextZ;
        if (p.NextZ != null)
            p.NextZ.PrevZ = p.PrevZ;
    }

    private static double SignedArea(double[] data, int start, int end)
    {
        double sum = 0;
        for (int i = start, j = end - 2; i < end; i += 2)
        {
            sum += (data[j] - data[i]) * (data[i + 1] + data[j + 1]);
            j = i;
        }
        return sum;
    }
}

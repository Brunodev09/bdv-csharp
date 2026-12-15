using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>Options for <see cref="SdfWrap.Wrap"/>: rays cast outward from points on the axis segment
/// <see cref="A"/>→<see cref="B"/> (a capsule parametrisation: cap rings, shaft rings, poles).</summary>
public sealed class SdfWrapOptions
{
    /// <summary>Axis start (cap A) and end (cap B). Equal points = a sphere wrap around <see cref="Axis"/>.</summary>
    public Vector3 A, B;
    /// <summary>Pole direction when A == B.</summary>
    public Vector3 Axis = Vector3.UnitY;
    /// <summary>Direction of φ = 0 (projected perpendicular to the axis); zero = automatic.</summary>
    public Vector3 Ref;
    public int Segments = 24;
    /// <summary>Rings along the shaft (including both equators); 1 for sphere wraps.</summary>
    public int Rings = 1;
    /// <summary>Cap rings strictly between pole and equator; −1 = open end (no cap, no pole).</summary>
    public int CapA = 6, CapB = 6;
    /// <summary>How far out rays start (must be outside the surface).</summary>
    public float MaxR = 0.3f;
    /// <summary>Remap of the shaft parameter (concentrate rings at joints).</summary>
    public Func<float, float>? ShaftFn;
    /// <summary>Remap of the cap polar fraction (0 = pole … 1 = equator).</summary>
    public Func<float, float>? CapFnA, CapFnB;
    /// <summary>Texture repeats per metre.</summary>
    public float UvScale = 2;
    /// <summary>Region mask for shells: a triangle is kept when its three vertices are.</summary>
    public Func<Vector3, bool>? Keep;
    /// <summary>Extra outward offset along the normal (shell thickness).</summary>
    public Func<Vector3, Vector3, float>? Push;
    /// <summary>Vertex colour (linear RGB).</summary>
    public SdfPainter? Color;
    /// <summary>Remove triangles whose centroid satisfies this (clean holes).</summary>
    public Func<Vector3, bool>? CutTri;
    /// <summary>Drop vertices whose ray found no surface within MaxR (or deeper than <see cref="MinR"/>).</summary>
    public bool DropMisses;
    public float MinR = float.NaN;
    /// <summary>Angular range of φ (radians): partial shells.</summary>
    public float Phi0 = 0, Phi1 = MathF.PI * 2;
}

/// <summary>
/// Meshers and tools that follow an <see cref="Sdf"/> with clean, ordered topology instead of a grid (MALLEUS kit
/// wrap.ts, refine.ts, conformStrip): radial shrink-wrap around star-shaped shapes (heads, torsos, limbs), adaptive
/// refinement against the field, and strips conforming to a surface. Rays are traced in parallel; results are
/// deterministic.
/// </summary>
public static class SdfWrap
{
    /// <summary>Distance along <paramref name="dir"/> from <paramref name="origin"/> to the OUTERMOST surface crossing
    /// within <paramref name="maxR"/> (sphere tracing inward from maxR, then bisection). Returns maxR when the start is
    /// inside, 0 when there is no surface.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code
    public static float TraceOut(Sdf f, Vector3 origin, Vector3 dir, float maxR)
    {
        float r = maxR;
        float d = f.Distance(origin + dir * r);
        if (d < 0)
            return maxR;
        float prev = r;
        for (int i = 0; i < 90; i++)
        {
            float step = d * 0.8f > 0.0003f ? d * 0.8f : 0.0003f;
            prev = r;
            r -= step;
            if (r <= 0)
            {
                r = 0;
                d = f.Distance(origin);
                break;
            }
            d = f.Distance(origin + dir * r);
            if (d < 0.00015f)
                break;
        }
        if (r <= 0 && d > 0)
            return 0;
        float lo = r, hi = prev;
        if (d < 0)
        {
            for (int k = 0; k < 12; k++)
            {
                float m = (lo + hi) * 0.5f;
                if (f.Distance(origin + dir * m) < 0)
                    lo = m;
                else
                    hi = m;
            }
            return (lo + hi) * 0.5f;
        }
        return r;
    }

    private readonly record struct Row(Vector3 O, float Ca, float Sa, bool Pole);

    /// <summary>Shrink-wrap: one vertex where each ray leaves the surface, ring/segment topology, gradient normals
    /// (TS kit <c>wrap</c>).</summary>
    public static Geometry Wrap(Sdf f, SdfWrapOptions o)
    {
        var A = o.A;
        var B = o.B;
        var AB = B - A;
        float len = AB.Length();
        var d = len > 1e-6f ? AB / len : Vector3.Normalize(o.Axis);
        var rf = o.Ref != Vector3.Zero ? o.Ref : (MathF.Abs(d.Z) > 0.9f ? Vector3.UnitY : Vector3.UnitZ);
        var e1 = Vector3.Normalize(rf - d * Vector3.Dot(rf, d));
        var e2 = Vector3.Cross(d, e1);
        int segs = o.Segments;
        float phi0 = o.Phi0, phi1 = o.Phi1;
        bool full = MathF.Abs(phi1 - phi0 - MathF.PI * 2) < 1e-6f;

        var rows = new List<Row>();
        if (o.CapA >= 0)
        {
            rows.Add(new Row(A, -1, 0, true));
            for (int i = 1; i <= o.CapA; i++)
            {
                float t = (float)i / (o.CapA + 1);
                if (o.CapFnA != null)
                    t = o.CapFnA(t);
                float th = t * MathF.PI * 0.5f;
                rows.Add(new Row(A, -MathF.Cos(th), MathF.Sin(th), false));
            }
        }
        int nr = Math.Max(1, o.Rings);
        for (int j = 0; j < nr; j++)
        {
            float u = nr == 1 ? 0.5f : (float)j / (nr - 1);
            if (o.ShaftFn != null)
                u = o.ShaftFn(u);
            rows.Add(new Row(A + AB * u, 0, 1, false));
        }
        if (o.CapB >= 0)
        {
            for (int i = o.CapB; i >= 1; i--)
            {
                float t = (float)i / (o.CapB + 1);
                if (o.CapFnB != null)
                    t = o.CapFnB(t);
                float th = t * MathF.PI * 0.5f;
                rows.Add(new Row(B, MathF.Cos(th), MathF.Sin(th), false));
            }
            rows.Add(new Row(B, 1, 0, true));
        }

        int cols = segs + 1, nv = rows.Count * cols;
        var pos = new Vector3[nv];
        var nrm = new Vector3[nv];
        var col = new Vector3[nv];
        var keep = new bool[nv];
        const float h = 0.0005f;
        // every ray is independent: rows in parallel (seams and poles copy their first column afterwards)
        Parallel.For(0, rows.Count, ri =>
        {
            var row = rows[ri];
            int last = row.Pole ? 1 : (full ? segs : cols);
            for (int s = 0; s < last; s++)
            {
                int vi = ri * cols + s;
                float ph = phi0 + (phi1 - phi0) * s / segs;
                var dir = Vector3.Normalize(d * row.Ca + (e1 * MathF.Cos(ph) + e2 * MathF.Sin(ph)) * row.Sa);
                float r = TraceOut(f, row.O, dir, o.MaxR);
                var p = row.O + dir * r;
                var g = new Vector3(f.Distance(p + new Vector3(h, 0, 0)) - f.Distance(p - new Vector3(h, 0, 0)),
                                    f.Distance(p + new Vector3(0, h, 0)) - f.Distance(p - new Vector3(0, h, 0)),
                                    f.Distance(p + new Vector3(0, 0, h)) - f.Distance(p - new Vector3(0, 0, h)));
                float gl = g.Length();
                var n = gl < 1e-12f ? dir : g / gl;
                if (o.Push != null)
                    p += n * o.Push(p, n);
                pos[vi] = p;
                nrm[vi] = n;
                col[vi] = o.Color != null ? o.Color(p, n) : Vector3.One;
                bool k = o.Keep == null || o.Keep(p);
                if (o.DropMisses && (r >= o.MaxR * 0.995f || (!float.IsNaN(o.MinR) && r < o.MinR && r > 0)))
                    k = false;
                keep[vi] = k;
            }
            for (int s = last; s < cols; s++)
            {
                int vi = ri * cols + s, src = ri * cols;
                pos[vi] = pos[src];
                nrm[vi] = nrm[src];
                col[vi] = col[src];
                keep[vi] = keep[src];
            }
        });

        // UVs: u along the circumference (mean circumference), v the cumulative mean row distance
        float circ = 0;
        int cn = 0;
        for (int ri = 0; ri < rows.Count; ri++)
        {
            if (rows[ri].Pole)
                continue;
            float c = 0;
            for (int s = 0; s < segs; s++)
                c += Vector3.Distance(pos[ri * cols + s + 1], pos[ri * cols + s]);
            circ += c;
            cn++;
        }
        circ = cn > 0 ? circ / cn : 1;
        var g2 = new Geometry(nv, rows.Count * segs * 6);
        float vacc = 0;
        for (int ri = 0; ri < rows.Count; ri++)
        {
            if (ri > 0)
            {
                float dd = 0;
                for (int s = 0; s < segs; s++)
                    dd += Vector3.Distance(pos[ri * cols + s], pos[(ri - 1) * cols + s]);
                vacc += dd / segs;
            }
            for (int s = 0; s < cols; s++)
            {
                int vi = ri * cols + s;
                g2.AddVertex(pos[vi], nrm[vi], new Vector2((float)s / segs * circ * o.UvScale, vacc * o.UvScale), new Vector4(col[vi], 1));
            }
        }
        for (int ri = 0; ri < rows.Count - 1; ri++)
            for (int s = 0; s < segs; s++)
            {
                int a = ri * cols + s, b = a + 1, c = a + cols, e = c + 1;
                if (rows[ri].Pole)
                {
                    Tri(a, e, c);
                    continue;
                }
                if (rows[ri + 1].Pole)
                {
                    Tri(a, b, c);
                    continue;
                }
                Tri(a, b, c);
                Tri(b, e, c);
            }
        if (o.Keep != null || o.CutTri != null || o.DropMisses)
            g2.Compact();
        return g2;

        void Tri(int i0, int i1, int i2)
        {
            if (!(keep[i0] && keep[i1] && keep[i2]))
                return;
            if (o.CutTri != null && o.CutTri((pos[i0] + pos[i1] + pos[i2]) / 3))
                return;
            g2.AddTriangle(i0, i1, i2);
        }
    }

    /// <summary>Split triangles whose centroid is in <paramref name="region"/> 1→4, projecting new interior-edge vertices
    /// onto the surface by Newton steps along the gradient (sharper features where it matters). Boundary midpoints stay
    /// on their straight edges (TS kit <c>refine</c>).</summary>
    public static Geometry Refine(Geometry g, Sdf f, Func<Vector3, bool> region, int levels = 1)
    {
        for (int l = 0; l < levels; l++)
            g = RefineOnce(g, f, region);
        return g;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]   // [malleus-people] build-time burst code
    private static Geometry RefineOnce(Geometry src, Sdf f, Func<Vector3, bool> region)
    {
        var g = src.Clone();
        var idx = g.Indices.ToArray();
        int nTri = idx.Length / 3, N = g.VertexCount;
        var marked = new bool[nTri];
        var edgeCount = new Dictionary<long, int>();
        long Key(int a, int b) => a < b ? (long)a * N + b : (long)b * N + a;
        for (int t = 0; t < nTri; t++)
        {
            int a = idx[t * 3], b = idx[t * 3 + 1], c = idx[t * 3 + 2];
            if (!region((g.Positions[a] + g.Positions[b] + g.Positions[c]) / 3))
                continue;
            marked[t] = true;
            foreach (var k in new[] { Key(a, b), Key(b, c), Key(c, a) })
                edgeCount[k] = edgeCount.GetValueOrDefault(k) + 1;
        }
        var mid = new Dictionary<long, int>();
        const float h = 0.0004f;
        bool hasCol = g.HasColors;
        int GetMid(int i, int j)
        {
            long k = Key(i, j);
            if (mid.TryGetValue(k, out int m))
                return m;
            var p = (g.Positions[i] + g.Positions[j]) / 2;
            var n = g.Normals[i] + g.Normals[j];
            if (edgeCount.GetValueOrDefault(k) >= 2)
            {
                for (int it = 0; it < 6; it++)
                {
                    float dd = f.Distance(p);
                    var gr = Grad(p);
                    p -= gr * dd;
                    if (MathF.Abs(dd) < 0.00005f)
                        break;
                }
                n = GradRaw(p);
            }
            float nl = n.Length();
            var uv = (g.Uvs[i] + g.Uvs[j]) / 2;
            m = hasCol ? g.AddVertex(p, nl > 0 ? n / nl : n, uv, (g.Colors![i] + g.Colors[j]) / 2) : g.AddVertex(p, nl > 0 ? n / nl : n, uv);
            mid[k] = m;
            return m;
        }
        Vector3 GradRaw(Vector3 p) => new(f.Distance(p + new Vector3(h, 0, 0)) - f.Distance(p - new Vector3(h, 0, 0)),
                                          f.Distance(p + new Vector3(0, h, 0)) - f.Distance(p - new Vector3(0, h, 0)),
                                          f.Distance(p + new Vector3(0, 0, h)) - f.Distance(p - new Vector3(0, 0, h)));
        Vector3 Grad(Vector3 p)
        {
            var v = GradRaw(p);
            float l = v.Length();
            return l > 0 ? v / l : v;
        }

        g.Indices.Clear();
        for (int t = 0; t < nTri; t++)
        {
            int a = idx[t * 3], b = idx[t * 3 + 1], c = idx[t * 3 + 2];
            if (!marked[t])
            {
                g.AddTriangle(a, b, c);
                continue;
            }
            int ab = GetMid(a, b), bc = GetMid(b, c), ca = GetMid(c, a);
            g.AddTriangle(a, ab, ca).AddTriangle(ab, b, bc).AddTriangle(ca, bc, c).AddTriangle(ab, bc, ca);
        }
        return g;
    }

    /// <summary>A sheet conforming to the surface along a centripetal Catmull-Rom curve (eyebrows, scars, straps on
    /// skin): points are projected onto the surface along rays from <paramref name="origin"/>, then lifted by
    /// <paramref name="thickness"/>(t, v) with v in −1…1 across (TS kit <c>conformStrip</c>).</summary>
    public static Geometry ConformStrip(Sdf f, Vector3 origin, IReadOnlyList<Vector3> points, Func<float, float> halfWidth,
                                        Func<float, float, float> thickness, int nu = 14, int nv = 4, float maxR = 0.3f)
    {
        var curve = new CatmullRomCurve3(points, closed: false, curveType: CatmullRomType.Centripetal);
        var g = new Geometry((nu + 1) * (nv + 1), nu * nv * 6);
        for (int i = 0; i <= nu; i++)
        {
            float t = (float)i / nu;
            var P = curve.GetPointAt(t);
            var T = curve.GetTangentAt(t);
            var across = Vector3.Normalize(Vector3.Cross(f.Normal(P, 0.0005f), T));
            for (int j = 0; j <= nv; j++)
            {
                float v = (float)j / nv * 2 - 1;
                var Q = P + across * (v * halfWidth(t));
                var dir = Vector3.Normalize(Q - origin);
                float r = maxR;
                for (int k = 0; k < 200; k++)
                {
                    float dd = f.Distance(origin + dir * r);
                    if (dd < 0.0001f)
                        break;
                    r -= MathF.Max(0.0001f, dd * 0.8f);
                }
                var S = origin + dir * r;
                var n = f.Normal(S, 0.0005f);
                g.AddVertex(S + n * thickness(t, v), Vector3.Zero, new Vector2(t, v * 0.5f + 0.5f), Vector4.One);
            }
        }
        int cols = nv + 1;
        for (int i = 0; i < nu; i++)
            for (int j = 0; j < nv; j++)
            {
                int a = i * cols + j, b = a + 1, c = a + cols, d2 = c + 1;
                g.AddTriangle(a, c, b).AddTriangle(b, c, d2);
            }
        g.ComputeNormals();
        // orient faces outward (compare with the field gradient at a sample)
        int mid = g.VertexCount / 2;
        if (Vector3.Dot(g.Normals[mid], f.Normal(g.Positions[mid], 0.0005f)) < 0)
            g.FlipFaces();
        return g;
    }
}

public sealed partial class Geometry
{
    /// <summary>Drop vertices no triangle references (keeps order).</summary>
    public Geometry Compact()
    {
        int n = VertexCount;
        var map = new int[n];
        Array.Fill(map, -1);
        int cnt = 0;
        var idx = CollectionsMarshal.AsSpan(Indices);
        foreach (int i in idx)
        if (map[i] < 0)
            map[i] = cnt++;
        if (cnt == n)
        {
            bool ordered = true;
            for (int i = 0; i < n && ordered; i++)
                ordered = map[i] == i;
            if (ordered)
                return this;
        }
        var p = Positions.ToArray();
        var nr = Normals.ToArray();
        var uv = Uvs.ToArray();
        var col = Colors?.ToArray();
        var order = new int[cnt];
        for (int v = 0; v < n; v++)
        if (map[v] >= 0)
            order[map[v]] = v;
        Positions.Clear();
        Normals.Clear();
        Uvs.Clear();
        Colors?.Clear();
        foreach (int v in order)
        {
            Positions.Add(p[v]);
            Normals.Add(nr[v]);
            Uvs.Add(uv[v]);
            if (col != null)
                Colors!.Add(col[v]);
        }
        for (int i = 0; i < idx.Length; i++)
            idx[i] = map[idx[i]];
        return this;
    }

    /// <summary>Multiply the vertex colours by an ambient-occlusion estimate from <paramref name="field"/>: five probes
    /// along each normal up to <paramref name="distance"/> (TS kit <c>bakeAO</c>; cheap, no ray casting — the field knows
    /// where the occluders are).</summary>
    public Geometry BakeAO(Sdf field, float distance = 0.03f, float strength = 1, float min = 0.25f)
    {
        EnsureColors();
        int n = VertexCount;
        var pts = new Vector3[n * 5];
        for (int i = 0; i < n; i++)
            for (int k = 1; k <= 5; k++)
                pts[i * 5 + k - 1] = Positions[i] + Normals[i] * (distance * k / 5);
        var d = new float[pts.Length];
        // batches in parallel (each worker evaluates whole chunks with SIMD)
        const int Chunk = 4096;
        Parallel.For(0, (pts.Length + Chunk - 1) / Chunk, c =>
        {
            int s = c * Chunk, e = Math.Min(pts.Length, s + Chunk);
            field.Evaluate(pts.AsSpan(s, e - s), d.AsSpan(s, e - s));
        });
        var cols = CollectionsMarshal.AsSpan(Colors!);
        for (int i = 0; i < n; i++)
        {
            float occ = 0, sca = 1;
            for (int k = 1; k <= 5; k++)
            {
                float hh = distance * k / 5;
                occ += MathF.Max(0, hh - d[i * 5 + k - 1]) * sca;
                sca *= 0.7f;
            }
            float ao = Math.Clamp(1 - strength * occ / (distance * 0.9f), min, 1);
            cols[i] = new Vector4(cols[i].X * ao, cols[i].Y * ao, cols[i].Z * ao, cols[i].W);
        }
        return this;
    }

    /// <summary>Keep the part where <paramref name="field"/>(p) ≥ 0, splitting triangles along the zero line with every
    /// attribute interpolated, so cut edges are smooth instead of stair-stepped (TS kit <c>clipField</c>).</summary>
    public Geometry ClipByField(Func<Vector3, float> field)
    {
        int nv = VertexCount;
        var f = new float[nv];
        for (int i = 0; i < nv; i++)
            f[i] = field(Positions[i]);
        var src = Clone();
        bool col = HasColors;
        Positions.Clear();
        Normals.Clear();
        Uvs.Clear();
        Indices.Clear();
        Colors?.Clear();
        Groups.Clear();
        var remap = new int[nv];
        Array.Fill(remap, -1);
        var edge = new Dictionary<long, int>();
        int Copy(int i)
        {
            if (remap[i] >= 0)
                return remap[i];
            remap[i] = col ? AddVertex(src.Positions[i], src.Normals[i], src.Uvs[i], src.Colors![i]) : AddVertex(src.Positions[i], src.Normals[i], src.Uvs[i]);
            return remap[i];
        }
        int Edge(int i, int j)
        {
            long k = i < j ? (long)i * nv + j : (long)j * nv + i;
            if (edge.TryGetValue(k, out int e))
                return e;
            float t = f[i] / (f[i] - f[j]);
            var n = Vector3.Lerp(src.Normals[i], src.Normals[j], t);
            n = n.LengthSquared() > 0 ? Vector3.Normalize(n) : n;
            e = col ? AddVertex(Vector3.Lerp(src.Positions[i], src.Positions[j], t), n, Vector2.Lerp(src.Uvs[i], src.Uvs[j], t), Vector4.Lerp(src.Colors![i], src.Colors[j], t))
                    : AddVertex(Vector3.Lerp(src.Positions[i], src.Positions[j], t), n, Vector2.Lerp(src.Uvs[i], src.Uvs[j], t));
            edge[k] = e;
            return e;
        }
        var idx = src.Indices;
        Span<int> v = stackalloc int[3];
        Span<bool> inside = stackalloc bool[3];
        for (int t = 0; t + 2 < idx.Count; t += 3)
        {
            int cnt = 0;
            for (int k = 0; k < 3; k++)
            {
                v[k] = idx[t + k];
                inside[k] = f[v[k]] >= 0;
                if (inside[k])
                    cnt++;
            }
            if (cnt == 0)
                continue;
            if (cnt == 3)
            {
                AddTriangle(Copy(v[0]), Copy(v[1]), Copy(v[2]));
                continue;
            }
            int r = 0;
            for (int k = 0; k < 3; k++)
            if (inside[k] == (cnt == 1))
            {
                r = k;
                break;
            }
            int a = v[r], b = v[(r + 1) % 3], c = v[(r + 2) % 3];
            if (cnt == 1)
                AddTriangle(Copy(a), Edge(a, b), Edge(a, c));
            else
            {
                int ab = Edge(a, b), ac = Edge(a, c);
                AddTriangle(ab, Copy(b), Copy(c)).AddTriangle(ab, Copy(c), ac);
            }
        }
        return this;
    }

    /// <summary>Grime: darker toward downward-facing surfaces, mottled with value noise (TS kit <c>grime</c>).</summary>
    public Geometry Grime(float amount = 0.25f, int seed = 1, float frequency = 18)
        => TintBy((p, n) =>
        {
            float v = ValueNoise.Sample(p.X * frequency, p.Y * frequency, p.Z * frequency, seed);
            float k = 1 - amount * (0.55f * v + 0.45f * MathF.Max(0, -n.Y));
            return new Vector4(k, k, k, 1);
        });

    /// <summary>A back-facing copy of every triangle offset by <paramref name="thickness"/> against the normal: a thin
    /// two-sided sheet (cloth strips, bandages, leaves) with its own lighting on each side (TS kit <c>doubleSide</c>).</summary>
    public Geometry MakeDoubleSided(float thickness)
    {
        var back = Clone();
        var p = CollectionsMarshal.AsSpan(back.Positions);
        var n = CollectionsMarshal.AsSpan(back.Normals);
        for (int i = 0; i < p.Length; i++)
            p[i] -= n[i] * thickness;
        back.FlipFaces();
        return Append(back);
    }

    /// <summary>A cylinder (or frustum) from <paramref name="a"/> (radius ra) to <paramref name="b"/> (radius rb).</summary>
    public static Geometry Rod(Vector3 a, Vector3 b, float ra, float rb = float.NaN, int radialSegments = 8, bool capped = true)
    {
        if (float.IsNaN(rb))
            rb = ra;
        float l = Vector3.Distance(a, b);
        var g = Cylinder(rb, ra, l, radialSegments, 1, !capped).Translate(0, l / 2, 0);
        return g.Rotate(Sdf.FromTo(Vector3.UnitY, l > 1e-9f ? (b - a) / l : Vector3.UnitY)).Translate(a);
    }
}

/// <summary>Options for <see cref="Geometry.Sweep"/>.</summary>
public sealed class SweepOptions
{
    /// <summary>Radius at curve parameter t (0…1): (rx, ry) for an elliptical section in the frame's normal/binormal.</summary>
    public Func<float, Vector2> Radius = _ => new Vector2(0.05f);
    public int RadialSegments = 8;
    /// <summary>Segments along the curve (0 = 4 per control point, at least 4).</summary>
    public int Segments;
    public bool CapStart, CapEnd, Closed;
    /// <summary>Initial frame normal hint (direction of rx).</summary>
    public Vector3 Up = Vector3.UnitZ;
    /// <summary>Twist (radians) at t.</summary>
    public Func<float, float>? Twist;
    /// <summary>Radial bump at (t, angle): warts, ridges, knots. Normals are recomputed when set.</summary>
    public Func<float, float, float>? Bump;
    /// <summary>Texture repeats per metre.</summary>
    public float UvScale = 4;
}

public sealed partial class Geometry
{
    /// <summary>
    /// A tube swept along a centripetal Catmull-Rom curve through <paramref name="points"/> with parallel-transport frames
    /// (no flips on straight runs, unlike Frenet frames), an elliptical radius that varies along the curve, optional
    /// twist and bumps, and slightly domed caps — MALLEUS's kit <c>tube</c>, the workhorse for limbs, horns, roots and
    /// fingers. Comes with white vertex colours so it merges with painted parts.
    /// </summary>
    public static Geometry Sweep(IReadOnlyList<Vector3> points, SweepOptions o)
    {
        var curve = new CatmullRomCurve3(points, o.Closed, CatmullRomType.Centripetal);
        int segs = o.Segments > 0 ? o.Segments : Math.Max(4, points.Count * 4);
        int rad = Math.Max(3, o.RadialSegments);
        var P = new Vector3[segs + 1];
        var T = new Vector3[segs + 1];
        var N = new Vector3[segs + 1];
        var Bn = new Vector3[segs + 1];
        for (int i = 0; i <= segs; i++)
        {
            float t = (float)i / segs;
            P[i] = curve.GetPointAt(t);
            T[i] = Vector3.Normalize(curve.GetTangentAt(t));
        }
        var n0 = o.Up;
        if (MathF.Abs(Vector3.Dot(n0, T[0])) > 0.95f)
            n0 = MathF.Abs(T[0].Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
        N[0] = Vector3.Normalize(n0 - T[0] * Vector3.Dot(n0, T[0]));
        Bn[0] = Vector3.Normalize(Vector3.Cross(T[0], N[0]));
        for (int i = 1; i <= segs; i++)
        {
            var axis = Vector3.Cross(T[i - 1], T[i]);
            var n = N[i - 1];
            if (axis.LengthSquared() > 1e-10f)
            {
                float ang = MathF.Acos(Math.Clamp(Vector3.Dot(T[i - 1], T[i]), -1, 1));
                n = Vector3.Transform(n, Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), ang));
            }
            N[i] = Vector3.Normalize(n - T[i] * Vector3.Dot(n, T[i]));
            Bn[i] = Vector3.Normalize(Vector3.Cross(T[i], N[i]));
        }
        float len = curve.GetLength();
        int cols = rad + 1;
        var g = new Geometry((segs + 1) * cols + 2 * (cols + 1), segs * rad * 6 + 6 * rad);
        g.EnsureColors();
        for (int i = 0; i <= segs; i++)
        {
            float t = (float)i / segs;
            var r = o.Radius(t);
            float tw = o.Twist?.Invoke(t) ?? 0;
            for (int j = 0; j <= rad; j++)
            {
                float a = (float)j / rad * MathF.PI * 2 + tw;
                float ca = MathF.Cos(a), sa = MathF.Sin(a);
                float b = o.Bump?.Invoke(t, a - tw) ?? 0;
                var p = P[i] + N[i] * (ca * (r.X + b)) + Bn[i] * (sa * (r.Y + b));
                var nn = SafeNormalize(N[i] * (ca * r.Y) + Bn[i] * (sa * r.X), N[i]);
                g.AddVertex(p, nn, new Vector2((float)j / rad * MathF.PI * 2 * MathF.Max(r.X, 0.005f) * o.UvScale, t * len * o.UvScale));
            }
        }
        for (int i = 0; i < segs; i++)
            for (int j = 0; j < rad; j++)
            {
                int a = i * cols + j, b = a + 1, c = a + cols, d = c + 1;
                g.AddTriangle(a, b, c).AddTriangle(b, d, c);
            }
        if (o.CapStart)
            Cap(0, -1);
        if (o.CapEnd)
            Cap(segs, 1);
        if (o.Bump != null)
            g.ComputeNormals();
        return g;

        void Cap(int ring, float sign)
        {
            float t = (float)ring / segs;
            var tn = T[ring] * sign;
            var r = o.Radius(t);
            float rr = MathF.Max(r.X, r.Y);
            int ci = g.AddVertex(P[ring] + tn * (rr * 0.6f), tn, new Vector2(0.5f, 0.5f));
            int start = g.VertexCount;
            for (int j = 0; j <= rad; j++)
            {
                int vi = ring * cols + j;
                g.AddVertex(g.Positions[vi], SafeNormalize(g.Normals[vi] * 0.4f + tn * 0.8f, tn), g.Uvs[vi]);
            }
            for (int j = 0; j < rad; j++)
            {
                if (sign > 0)
                    g.AddTriangle(ci, start + j, start + j + 1);
                else
                    g.AddTriangle(ci, start + j + 1, start + j);
            }
        }
    }

    /// <summary>A flat strip along a centripetal Catmull-Rom curve (cloth strips, bandages, hair cards); two-sided with
    /// <paramref name="thickness"/> unless <paramref name="doubleSided"/> is false (TS kit <c>ribbon</c>).</summary>
    public static Geometry Ribbon(IReadOnlyList<Vector3> points, Func<float, float> width, Func<float, Vector3, Vector3, Vector3>? side = null,
                                  int segments = 0, int widthSegments = 2, Func<float, float, float>? wave = null,
                                  bool doubleSided = true, float thickness = 0.002f)
    {
        var curve = new CatmullRomCurve3(points, false, CatmullRomType.Centripetal);
        int segs = segments > 0 ? segments : Math.Max(4, points.Count * 3);
        int ws = Math.Max(1, widthSegments), cols = ws + 1;
        float len = curve.GetLength();
        var g = new Geometry((segs + 1) * cols, segs * ws * 6);
        g.EnsureColors();
        for (int i = 0; i <= segs; i++)
        {
            float t = (float)i / segs;
            var p = curve.GetPointAt(t);
            var tan = Vector3.Normalize(curve.GetTangentAt(t));
            var sd = side?.Invoke(t, p, tan) ?? Vector3.UnitX;
            sd = Vector3.Normalize(sd - tan * Vector3.Dot(sd, tan));
            var n = Vector3.Normalize(Vector3.Cross(sd, tan));
            float w = width(t);
            for (int j = 0; j <= ws; j++)
            {
                float s = (float)j / ws * 2 - 1;
                float wv = wave?.Invoke(t, s) ?? 0;
                g.AddVertex(p + sd * (s * w * 0.5f) + n * wv, n, new Vector2((s * 0.5f + 0.5f) * w * 4, t * len * 4));
            }
        }
        for (int i = 0; i < segs; i++)
            for (int j = 0; j < ws; j++)
            {
                int a = i * cols + j, b = a + 1, c = a + cols, d = c + 1;
                g.AddTriangle(a, b, c).AddTriangle(b, d, c);
            }
        if (wave != null)
            g.ComputeNormals();
        return doubleSided ? g.MakeDoubleSided(thickness) : g;
    }
}

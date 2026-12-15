using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

public sealed partial class Geometry
{
    /// <summary>Smooth normals, three.js <c>computeVertexNormals()</c> semantics: each vertex gets the
    /// area-weighted average of the faces that index it. Vertices that are merely co-located (a UV
    /// seam, a box edge) are NOT averaged — use <see cref="ComputeNormals(float)"/> for that.</summary>
    public Geometry ComputeNormals()
    {
        var p = CollectionsMarshal.AsSpan(Positions);
        var acc = new Vector3[p.Length];
        var idx = CollectionsMarshal.AsSpan(Indices);
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            int a = idx[t], b = idx[t + 1], c = idx[t + 2];
            var fn = Vector3.Cross(p[b] - p[a], p[c] - p[a]);   // length = 2 x area: area weighting
            acc[a] += fn;
            acc[b] += fn;
            acc[c] += fn;
        }
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int i = 0; i < n.Length; i++)
            n[i] = SafeNormalize(acc[i], n[i] == default ? Vector3.UnitY : n[i]);
        return this;
    }

    /// <summary>
    /// Normals with a crease angle. Faces meeting at a shared POSITION (whatever their vertex index)
    /// are averaged when the angle between them is below <paramref name="creaseAngleDegrees"/>; above
    /// it the edge stays hard and vertices are split as needed. Angle-weighted (robust with mixed
    /// triangle sizes). <c>ComputeNormals(180)</c> = fully smooth, also across UV seams;
    /// <c>ComputeNormals(30)</c> keeps a box's edges crisp but smooths a cylinder's side.
    /// </summary>
    public Geometry ComputeNormals(float creaseAngleDegrees)
    {
        int triCount = TriangleCount;
        if (triCount == 0)
            return this;
        var p = CollectionsMarshal.AsSpan(Positions);
        var idx = CollectionsMarshal.AsSpan(Indices);

        // Face normals + per-corner angles.
        var faceN = new Vector3[triCount];
        var cornerW = new float[triCount * 3];
        for (int t = 0; t < triCount; t++)
        {
            Vector3 a = p[idx[3 * t]], b = p[idx[3 * t + 1]], c = p[idx[3 * t + 2]];
            faceN[t] = SafeNormalize(Vector3.Cross(b - a, c - a), Vector3.Zero);
            cornerW[3 * t] = Angle(b - a, c - a);
            cornerW[3 * t + 1] = Angle(c - b, a - b);
            cornerW[3 * t + 2] = Angle(a - c, b - c);
        }

        // Group corners by welded position (CSR layout: groupStart/groupCorners).
        var group = WeldGroups(Positions, PositionTolerance(), out int groupCount);
        var groupStart = new int[groupCount + 1];
        for (int c = 0; c < idx.Length; c++)
            groupStart[group[idx[c]] + 1]++;
        for (int g = 0; g < groupCount; g++)
            groupStart[g + 1] += groupStart[g];
        var fill = (int[])groupStart.Clone();
        var groupCorners = new int[idx.Length];
        for (int c = 0; c < idx.Length; c++)
            groupCorners[fill[group[idx[c]]]++] = c;

        float cosCrease = creaseAngleDegrees >= 180f ? -2f : MathF.Cos(creaseAngleDegrees * MathF.PI / 180f) - 1e-5f;
        var cornerN = new Vector3[idx.Length];
        for (int c = 0; c < idx.Length; c++)
        {
            int t = c / 3;
            var fn = faceN[t];
            int g = group[idx[c]];
            var sum = Vector3.Zero;
            for (int k = groupStart[g]; k < groupStart[g + 1]; k++)
            {
                int c2 = groupCorners[k];
                var fn2 = faceN[c2 / 3];
                if (Vector3.Dot(fn, fn2) >= cosCrease)
                    sum += fn2 * cornerW[c2];
            }
            cornerN[c] = SafeNormalize(sum, fn == Vector3.Zero ? Normals[idx[c]] : fn);
        }
        return RebuildFromCorners(cornerN, null);
    }

    /// <summary>Faceted look: every triangle gets its own three vertices carrying the face normal
    /// (three.js <c>toNonIndexed().computeVertexNormals()</c>).</summary>
    public Geometry FlatNormals()
    {
        Unindex();
        var p = CollectionsMarshal.AsSpan(Positions);
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int t = 0; t + 2 < p.Length; t += 3)
        {
            var fn = SafeNormalize(Vector3.Cross(p[t + 1] - p[t], p[t + 2] - p[t]), n[t]);
            n[t] = n[t + 1] = n[t + 2] = fn;
        }
        return this;
    }

    /// <summary>Give every triangle corner its own vertex (three.js <c>toNonIndexed()</c>).</summary>
    public Geometry Unindex()
    {
        var idx = Indices.ToArray();
        var p = Positions.ToArray();
        var n = Normals.ToArray();
        var uv = Uvs.ToArray();
        var col = Colors?.ToArray();
        Positions.Clear();
        Normals.Clear();
        Uvs.Clear();
        Indices.Clear();
        Colors?.Clear();
        Positions.EnsureCapacity(idx.Length);
        Normals.EnsureCapacity(idx.Length);
        Uvs.EnsureCapacity(idx.Length);
        for (int i = 0; i < idx.Length; i++)
        {
            int s = idx[i];
            Positions.Add(p[s]);
            Normals.Add(n[s]);
            Uvs.Add(uv[s]);
            if (col != null)
                Colors!.Add(col[s]);
            Indices.Add(i);
        }
        return this;
    }

    /// <summary>Merge vertices whose position, normal, uv and colour all match within
    /// <paramref name="tolerance"/> (three.js <c>mergeVertices</c>). Shrinks unindexed or duplicated
    /// data without changing how it looks.</summary>
    public Geometry MergeVertices(float tolerance = 1e-4f)
    {
        // three.js's quantisation, exactly: trunc(v · 10^log10(1/tol) + tol/2 · that), in double, on every attribute —
        // so a ported mesh merges to the same vertices
        double tol = Math.Max(tolerance, double.Epsilon);
        double mult = Math.Pow(10, Math.Log10(1 / tol)), add = tol * 0.5 * mult;
        var map = new Dictionary<VKey, int>(VertexCount);
        var p = Positions.ToArray();
        var n = Normals.ToArray();
        var uv = Uvs.ToArray();
        var col = Colors?.ToArray();
        Positions.Clear();
        Normals.Clear();
        Uvs.Clear();
        Colors?.Clear();
        // walk the triangles (as three.js does): vertices come out in first-use order and unused ones are dropped
        var idx = CollectionsMarshal.AsSpan(Indices);
        for (int k = 0; k < idx.Length; k++)
        {
            int i = idx[k];
            var key = new VKey(Q(p[i].X), Q(p[i].Y), Q(p[i].Z), Q(n[i].X), Q(n[i].Y), Q(n[i].Z),
                               Q(uv[i].X), Q(uv[i].Y),
                               col != null ? Q(col[i].X) : 0, col != null ? Q(col[i].Y) : 0,
                               col != null ? Q(col[i].Z) : 0, col != null ? Q(col[i].W) : 0);
            if (!map.TryGetValue(key, out int ni))
            {
                ni = Positions.Count;
                map[key] = ni;
                Positions.Add(p[i]);
                Normals.Add(n[i]);
                Uvs.Add(uv[i]);
                if (col != null)
                    Colors!.Add(col[i]);
            }
            idx[k] = ni;
        }
        RemoveDegenerateTriangles();
        return this;

        long Q(float v) => (long)Math.Truncate(v * mult + add);
    }

    /// <summary>Weld vertices that share a position (within <paramref name="tolerance"/>), ignoring
    /// normals and uvs — the first vertex's attributes win. Makes a mesh topologically closed (no
    /// cracks when displacing) at the cost of UV seams; recompute normals afterwards.</summary>
    public Geometry Weld(float tolerance = 1e-4f)
    {
        var group = WeldGroups(Positions, tolerance, out int groups);
        var firstOf = new int[groups];
        Array.Fill(firstOf, -1);
        var p = Positions.ToArray();
        var n = Normals.ToArray();
        var uv = Uvs.ToArray();
        var col = Colors?.ToArray();
        Positions.Clear();
        Normals.Clear();
        Uvs.Clear();
        Colors?.Clear();
        var remap = new int[p.Length];
        for (int i = 0; i < p.Length; i++)
        {
            int g = group[i];
            if (firstOf[g] < 0)
            {
                firstOf[g] = Positions.Count;
                Positions.Add(p[i]);
                Normals.Add(n[i]);
                Uvs.Add(uv[i]);
                if (col != null)
                    Colors!.Add(col[i]);
            }
            remap[i] = firstOf[g];
        }
        var idx = CollectionsMarshal.AsSpan(Indices);
        for (int i = 0; i < idx.Length; i++)
            idx[i] = remap[idx[i]];
        RemoveDegenerateTriangles();
        return this;
    }

    /// <summary>Re-normalise every normal (after hand edits).</summary>
    public Geometry NormalizeNormals()
    {
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int i = 0; i < n.Length; i++)
            n[i] = SafeNormalize(n[i], Vector3.UnitY);
        return this;
    }

    /// <summary>Drop triangles that reference the same vertex twice (left behind by welding).</summary>
    public Geometry RemoveDegenerateTriangles()
    {
        Groups.Clear();   // triangles are removed: the ranges would no longer line up
        var idx = Indices;
        int w = 0;
        for (int t = 0; t + 2 < idx.Count; t += 3)
        {
            int a = idx[t], b = idx[t + 1], c = idx[t + 2];
            if (a == b || b == c || a == c)
                continue;
            idx[w++] = a;
            idx[w++] = b;
            idx[w++] = c;
        }
        idx.RemoveRange(w, idx.Count - w);
        return this;
    }

    // ── internals ───────────────────────────────────────────────────────────────────────────

    private readonly record struct VKey(long Px, long Py, long Pz, long Nx, long Ny, long Nz, long U, long V, long Cr, long Cg, long Cb, long Ca);

    /// <summary>Weld tolerance relative to the model's size: 1e-5 of the bounds diagonal, never
    /// below 1e-6 m — tight enough to keep genuinely separate vertices apart.</summary>
    internal float PositionTolerance()
    {
        float diag = GetBounds().Size.Length();
        return MathF.Max(diag * 1e-5f, 1e-6f);
    }

    /// <summary>Assign each position a group id; positions within <paramref name="tol"/> of each
    /// other share a group. A spatial hash with a 27-cell neighbourhood, so two points straddling a
    /// cell boundary still meet.</summary>
    internal static int[] WeldGroups(List<Vector3> positions, float tol, out int groupCount)
    {
        var p = CollectionsMarshal.AsSpan(positions);
        var group = new int[p.Length];
        float inv = 1f / tol;
        float tol2 = tol * tol;
        var cells = new Dictionary<(int, int, int), List<int>>(p.Length);
        var reps = new List<int>();   // representative vertex per group
        for (int i = 0; i < p.Length; i++)
        {
            int cx = (int)MathF.Floor(p[i].X * inv), cy = (int)MathF.Floor(p[i].Y * inv), cz = (int)MathF.Floor(p[i].Z * inv);
            int found = -1;
            for (int dx = -1; dx <= 1 && found < 0; dx++)
                for (int dy = -1; dy <= 1 && found < 0; dy++)
                    for (int dz = -1; dz <= 1 && found < 0; dz++)
                    {
                        if (!cells.TryGetValue((cx + dx, cy + dy, cz + dz), out var list))
                            continue;
                        foreach (int g in list)
                            if (Vector3.DistanceSquared(p[reps[g]], p[i]) <= tol2)
                            {
                                found = g;
                                break;
                            }
                    }
            if (found < 0)
            {
                found = reps.Count;
                reps.Add(i);
                var key = (cx, cy, cz);
                if (!cells.TryGetValue(key, out var list))
                    cells[key] = list = new List<int>(2);
                list.Add(found);
            }
            group[i] = found;
        }
        groupCount = reps.Count;
        return group;
    }

    /// <summary>Rebuild the vertex arrays from per-corner normals and/or uvs: one vertex per
    /// distinct (source vertex, corner attributes), shared between corners that agree.</summary>
    internal Geometry RebuildFromCorners(Vector3[]? cornerNormals, Vector2[]? cornerUvs)
    {
        var idx = Indices.ToArray();
        var p = Positions.ToArray();
        var n = Normals.ToArray();
        var uv = Uvs.ToArray();
        var col = Colors?.ToArray();
        Positions.Clear();
        Normals.Clear();
        Uvs.Clear();
        Colors?.Clear();
        Indices.Clear();
        var map = new Dictionary<(int, int, int, int, int, int), int>(idx.Length);
        for (int c = 0; c < idx.Length; c++)
        {
            int s = idx[c];
            var nn = cornerNormals != null ? cornerNormals[c] : n[s];
            var tt = cornerUvs != null ? cornerUvs[c] : uv[s];
            var key = (s, (int)MathF.Round(nn.X * 4096), (int)MathF.Round(nn.Y * 4096), (int)MathF.Round(nn.Z * 4096),
                       (int)MathF.Round(tt.X * 65536), (int)MathF.Round(tt.Y * 65536));
            if (!map.TryGetValue(key, out int ni))
            {
                ni = Positions.Count;
                map[key] = ni;
                Positions.Add(p[s]);
                Normals.Add(nn);
                Uvs.Add(tt);
                if (col != null)
                    Colors!.Add(col[s]);
            }
            Indices.Add(ni);
        }
        return this;
    }

    private static float Angle(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        if (la < 1e-20f || lb < 1e-20f)
            return 0f;
        return MathF.Acos(Math.Clamp(Vector3.Dot(a, b) / (la * lb), -1f, 1f));
    }
}

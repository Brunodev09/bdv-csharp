using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>A range of <see cref="Geometry.Indices"/> (<see cref="Start"/>, <see cref="Count"/> indices — 3 per
/// triangle) drawn with material slot <see cref="MaterialIndex"/>.</summary>
public readonly record struct GeometryGroup(int Start, int Count, int MaterialIndex);

public sealed partial class Geometry
{
    /// <summary>Material ranges, as three.js geometry groups: <see cref="Box"/> has one per face (0…5), <see cref="Cylinder"/>
    /// torso / top / bottom (0, 1, 2), <see cref="Extrude"/> caps / sides (0, 1); <see cref="MergeWithGroups"/> gives each
    /// part its own. Kept by transforms, <see cref="Append"/>, <see cref="Clone"/> and normal ops; cleared by ops that drop
    /// triangles (<see cref="RemoveDegenerateTriangles"/>, <see cref="Weld"/>, <see cref="ClipByField"/>). The engine draws
    /// one material per mesh: <see cref="SplitByGroups"/> turns the ranges into one geometry per material slot.</summary>
    public List<GeometryGroup> Groups { get; } = new();

    public Geometry AddGroup(int start, int count, int materialIndex = 0)
    {
        Groups.Add(new GeometryGroup(start, count, materialIndex));
        return this;
    }
    public Geometry ClearGroups()
    {
        Groups.Clear();
        return this;
    }

    /// <summary>One geometry per material slot, in slot order (triangles outside every group go to slot 0), each with
    /// only the vertices it uses: <c>var parts = Geometry.Box().SplitByGroups(); for (int i = 0; i &lt; parts.Length; i++)
    /// w.Add(parts[i].Geometry).Material(faces[parts[i].MaterialIndex]);</c></summary>
    public (int MaterialIndex, Geometry Geometry)[] SplitByGroups()
    {
        int nTri = TriangleCount;
        var slot = new int[nTri];
        foreach (var gr in Groups)
            for (int t = gr.Start / 3; t < Math.Min(nTri, (gr.Start + gr.Count) / 3); t++)
                slot[t] = gr.MaterialIndex;
        var slots = slot.Distinct().OrderBy(s => s).ToArray();
        var res = new (int, Geometry)[slots.Length];
        var map = new int[VertexCount];
        for (int si = 0; si < slots.Length; si++)
        {
            Array.Fill(map, -1);
            var g = new Geometry();
            if (Colors != null)
                g.EnsureColors();
            for (int t = 0; t < nTri; t++)
            {
                if (slot[t] != slots[si])
                    continue;
                for (int k = 0; k < 3; k++)
                {
                    int v = Indices[t * 3 + k];
                    if (map[v] < 0)
                        map[v] = Colors != null ? g.AddVertex(Positions[v], Normals[v], Uvs[v], Colors[v]) : g.AddVertex(Positions[v], Normals[v], Uvs[v]);
                    g.Indices.Add(map[v]);
                }
            }
            res[si] = (slots[si], g);
        }
        return res;
    }

    /// <summary>Merge into one geometry where part i becomes group i (material slot i) — three.js
    /// <c>mergeGeometries(parts, true)</c>: one buffer, a material per part.</summary>
    public static Geometry MergeWithGroups(params Geometry[] parts)
    {
        var g = new Geometry();
        for (int i = 0; i < parts.Length; i++)
        {
            int s = g.Indices.Count;
            var p = parts[i].Groups.Count > 0 ? parts[i].Clone().ClearGroups() : parts[i];
            g.Append(p);
            g.AddGroup(s, g.Indices.Count - s, i);
        }
        return g;
    }

    /// <summary>Per-vertex tangents for normal mapping (xyz = tangent along +u, w = ±1 handedness of the bitangent), from
    /// the uv derivatives of every triangle, accumulated and Gram–Schmidt-orthogonalised against the normal — the
    /// standard (three.js <c>computeTangents</c>) construction, computed from this geometry's uvs (row 0 = v 0).
    /// Attach with <see cref="BuildMesh(bool)"/> or <c>mesh.SetAttribute("tangent", …, 4)</c>.</summary>
    public Vector4[] ComputeTangents()
    {
        int n = VertexCount;
        var tan1 = new Vector3[n];
        var tan2 = new Vector3[n];
        var p = CollectionsMarshal.AsSpan(Positions);
        var uv = CollectionsMarshal.AsSpan(Uvs);
        var idx = CollectionsMarshal.AsSpan(Indices);
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            int a = idx[t], b = idx[t + 1], c = idx[t + 2];
            var e1 = p[b] - p[a];
            var e2 = p[c] - p[a];
            var d1 = uv[b] - uv[a];
            var d2 = uv[c] - uv[a];
            float r = d1.X * d2.Y - d2.X * d1.Y;
            if (!float.IsFinite(1 / r) || r == 0)
                continue;
            r = 1 / r;
            var sdir = (e1 * d2.Y - e2 * d1.Y) * r;
            var tdir = (e2 * d1.X - e1 * d2.X) * r;
            tan1[a] += sdir;
            tan1[b] += sdir;
            tan1[c] += sdir;
            tan2[a] += tdir;
            tan2[b] += tdir;
            tan2[c] += tdir;
        }
        var res = new Vector4[n];
        var nr = CollectionsMarshal.AsSpan(Normals);
        for (int v = 0; v < n; v++)
        {
            var nn = nr[v];
            var t = tan1[v];
            var o = t - nn * Vector3.Dot(nn, t);
            float l = o.Length();
            if (l < 1e-12f)
            {
                // no uv gradient here: any unit vector perpendicular to the normal
                o = Vector3.Cross(MathF.Abs(nn.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX, nn);
                l = o.Length();
            }
            o /= l;
            float w = Vector3.Dot(Vector3.Cross(nn, t), tan2[v]) < 0 ? -1 : 1;
            res[v] = new Vector4(o, w);
        }
        return res;
    }

    /// <summary><see cref="BuildMesh()"/>, with a <c>tangent</c> vertex attribute (vec4) when <paramref name="tangents"/>.</summary>
    public Mesh BuildMesh(bool tangents)
    {
        var m = BuildMesh();
        if (tangents)
            m.SetAttribute("tangent", MemoryMarshal.Cast<Vector4, float>(ComputeTangents().AsSpan()).ToArray(), 4);
        return m;
    }

    /// <summary>Write the vertices interleaved into <paramref name="dst"/> with the given attributes in this order:
    /// position (3), normal (3), uv (2), colour (4), tangent (4) — any subset. One buffer, one stride: a custom vertex
    /// layout for <see cref="MeshAttributeBuffer"/> or GPU upload. Returns the stride in floats.</summary>
    public int WriteInterleaved(Span<float> dst, VertexChannels channels)
    {
        int stride = Stride(channels);
        if (dst.Length < stride * VertexCount)
            throw new ArgumentException($"Geometry.WriteInterleaved: need {stride * VertexCount} floats, got {dst.Length}");
        Vector4[]? tan = (channels & VertexChannels.Tangent) != 0 ? ComputeTangents() : null;
        for (int v = 0, o = 0; v < VertexCount; v++)
        {
            if ((channels & VertexChannels.Position) != 0)
            {
                var q = Positions[v];
                dst[o++] = q.X;
                dst[o++] = q.Y;
                dst[o++] = q.Z;
            }
            if ((channels & VertexChannels.Normal) != 0)
            {
                var q = Normals[v];
                dst[o++] = q.X;
                dst[o++] = q.Y;
                dst[o++] = q.Z;
            }
            if ((channels & VertexChannels.Uv) != 0)
            {
                var q = Uvs[v];
                dst[o++] = q.X;
                dst[o++] = q.Y;
            }
            if ((channels & VertexChannels.Color) != 0)
            {
                var q = Colors != null ? Colors[v] : Vector4.One;
                dst[o++] = q.X;
                dst[o++] = q.Y;
                dst[o++] = q.Z;
                dst[o++] = q.W;
            }
            if (tan != null)
            {
                var q = tan[v];
                dst[o++] = q.X;
                dst[o++] = q.Y;
                dst[o++] = q.Z;
                dst[o++] = q.W;
            }
        }
        return stride;
    }

    /// <summary>Floats per vertex for <see cref="WriteInterleaved"/>.</summary>
    public static int Stride(VertexChannels c) =>
        ((c & VertexChannels.Position) != 0 ? 3 : 0) + ((c & VertexChannels.Normal) != 0 ? 3 : 0) + ((c & VertexChannels.Uv) != 0 ? 2 : 0)
      + ((c & VertexChannels.Color) != 0 ? 4 : 0) + ((c & VertexChannels.Tangent) != 0 ? 4 : 0);
}

/// <summary>Vertex attributes for <see cref="Geometry.WriteInterleaved"/>.</summary>
[Flags]
public enum VertexChannels
{
    Position = 1, Normal = 2, Uv = 4, Color = 8, Tangent = 16,
    /// <summary>The engine's static mesh layout (position, normal, uv).</summary>
    Standard = Position | Normal | Uv,
}

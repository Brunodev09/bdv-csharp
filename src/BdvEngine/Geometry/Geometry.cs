using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>
/// A mutable, CPU-side triangle mesh — BdvEngine's three.js <c>BufferGeometry</c>. Build one from a
/// generator (<see cref="Box"/>, <see cref="Sphere"/>, <see cref="Lathe"/>, <see cref="Extrude"/>,
/// <see cref="Tube"/>, ...) or vertex by vertex, chain edits, then hand it to the renderer:
/// <code>
/// w.Add(Geometry.Box(1, 1, 1).Translate(0, 0.5f, 0)).Material(mat);       // implicit MeshSpec
/// var mesh = Geometry.Sphere(0.5f).ToMesh();                               // a shareable Mesh
/// </code>
///
/// <para>Conventions (same as the rest of the engine): metres, Y-up, counter-clockwise front faces,
/// UV (0,0) = TOP-left of the image (glTF convention — a texture row 0 is v = 0). Generators match
/// three.js layouts and vertex counts exactly; only V is flipped (<c>v = 1 - v_three</c>) so a
/// texture appears upright exactly as it does in three.js.</para>
///
/// <para>Data lives in plain lists (<see cref="Positions"/>, <see cref="Normals"/>, <see cref="Uvs"/>,
/// optional <see cref="Colors"/>, <see cref="Indices"/>) that you may edit directly. Every vertex
/// always has a position, normal and uv; colours are all-or-nothing (white is filled in for vertices
/// added before colours existed).</para>
/// </summary>
public sealed partial class Geometry
{
    /// <summary>Vertex positions (metres).</summary>
    public List<Vector3> Positions
    {
        get;
    }
    /// <summary>Vertex normals (unit length after any normal op).</summary>
    public List<Vector3> Normals
    {
        get;
    }
    /// <summary>Texture coordinates, (0,0) = top-left of the image.</summary>
    public List<Vector2> Uvs
    {
        get;
    }
    /// <summary>Optional per-vertex RGBA (linear multipliers, 1 = unchanged). Null until a colour op
    /// (or <see cref="EnsureColors"/>) creates it. Exported as the mesh's COLOR_0 attribute, which the
    /// shaders multiply into the material's base colour.</summary>
    public List<Vector4>? Colors
    {
        get; private set;
    }
    /// <summary>Triangle list, three indices per triangle, counter-clockwise = front.</summary>
    public List<int> Indices
    {
        get;
    }

    /// <summary>Number of vertices.</summary>
    public int VertexCount => Positions.Count;
    /// <summary>Number of triangles.</summary>
    public int TriangleCount => Indices.Count / 3;
    /// <summary>True when per-vertex colours exist.</summary>
    public bool HasColors => Colors != null;

    public Geometry() : this(0, 0) { }

    /// <summary>Empty geometry with preallocated capacity.</summary>
    public Geometry(int vertexCapacity, int indexCapacity)
    {
        Positions = new List<Vector3>(vertexCapacity);
        Normals = new List<Vector3>(vertexCapacity);
        Uvs = new List<Vector2>(vertexCapacity);
        Indices = new List<int>(indexCapacity);
    }

    // ── building ────────────────────────────────────────────────────────────────────────────

    /// <summary>Append a vertex; returns its index. Normal and uv default to zero.</summary>
    public int AddVertex(Vector3 position, Vector3 normal = default, Vector2 uv = default)
    {
        Positions.Add(position);
        Normals.Add(normal);
        Uvs.Add(uv);
        Colors?.Add(Vector4.One);
        return Positions.Count - 1;
    }

    /// <summary>Append a coloured vertex; returns its index. Creates the colour channel if needed.</summary>
    public int AddVertex(Vector3 position, Vector3 normal, Vector2 uv, Vector4 color)
    {
        EnsureColors();
        Positions.Add(position);
        Normals.Add(normal);
        Uvs.Add(uv);
        Colors!.Add(color);
        return Positions.Count - 1;
    }

    /// <summary>Add a triangle by vertex index (counter-clockwise = front face).</summary>
    public Geometry AddTriangle(int a, int b, int c)
    {
        Indices.Add(a);
        Indices.Add(b);
        Indices.Add(c);
        return this;
    }

    /// <summary>Add a quad <c>a-b-c-d</c> (counter-clockwise) as triangles (a,b,c) and (a,c,d).</summary>
    public Geometry AddQuad(int a, int b, int c, int d)
    {
        Indices.Add(a);
        Indices.Add(b);
        Indices.Add(c);
        Indices.Add(a);
        Indices.Add(c);
        Indices.Add(d);
        return this;
    }

    /// <summary>Add a flat-shaded triangle with its own three vertices (normal from the winding).</summary>
    public Geometry AddTriangle(Vector3 a, Vector3 b, Vector3 c)
    {
        var n = SafeNormalize(Vector3.Cross(b - a, c - a), Vector3.UnitY);
        int i = AddVertex(a, n, new Vector2(0, 1));
        AddVertex(b, n, new Vector2(1, 1));
        AddVertex(c, n, new Vector2(0.5f, 0));
        return AddTriangle(i, i + 1, i + 2);
    }

    /// <summary>Add a flat-shaded quad with its own four vertices. Corners counter-clockwise starting
    /// bottom-left; uvs map the full texture upright onto it.</summary>
    public Geometry AddQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        var n = SafeNormalize(Vector3.Cross(b - a, c - a) + Vector3.Cross(c - a, d - a), Vector3.UnitY);
        int i = AddVertex(a, n, new Vector2(0, 1));
        AddVertex(b, n, new Vector2(1, 1));
        AddVertex(c, n, new Vector2(1, 0));
        AddVertex(d, n, new Vector2(0, 0));
        return AddQuad(i, i + 1, i + 2, i + 3);
    }

    /// <summary>Create the colour channel (all white) if it doesn't exist yet.</summary>
    public Geometry EnsureColors()
    {
        if (Colors != null)
            return this;
        Colors = new List<Vector4>(Math.Max(Positions.Capacity, Positions.Count));
        for (int i = 0; i < Positions.Count; i++)
            Colors.Add(Vector4.One);
        return this;
    }

    /// <summary>Drop the colour channel.</summary>
    public Geometry ClearColors()
    {
        Colors = null;
        return this;
    }

    /// <summary>Remove everything.</summary>
    public Geometry Clear()
    {
        Positions.Clear();
        Normals.Clear();
        Uvs.Clear();
        Indices.Clear();
        Colors = null;
        Groups.Clear();
        return this;
    }

    // ── transforms ──────────────────────────────────────────────────────────────────────────

    public Geometry Translate(float x, float y, float z) => Translate(new Vector3(x, y, z));

    public Geometry Translate(Vector3 offset)
    {
        var p = CollectionsMarshal.AsSpan(Positions);
        for (int i = 0; i < p.Length; i++)
            p[i] += offset;
        return this;
    }

    /// <summary>Rotate about the X axis (radians, right-handed — same as three.js).</summary>
    public Geometry RotateX(float radians) => Apply(Matrix4x4.CreateRotationX(radians));
    /// <summary>Rotate about the Y axis (radians).</summary>
    public Geometry RotateY(float radians) => Apply(Matrix4x4.CreateRotationY(radians));
    /// <summary>Rotate about the Z axis (radians).</summary>
    public Geometry RotateZ(float radians) => Apply(Matrix4x4.CreateRotationZ(radians));
    public Geometry Rotate(Quaternion rotation) => Apply(Matrix4x4.CreateFromQuaternion(rotation));
    public Geometry Rotate(Vector3 axis, float radians) => Apply(Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(axis), radians));

    public Geometry Scale(float uniform) => Scale(new Vector3(uniform));
    public Geometry Scale(float x, float y, float z) => Scale(new Vector3(x, y, z));
    public Geometry Scale(Vector3 s) => Apply(Matrix4x4.CreateScale(s));

    /// <summary>Transform by an arbitrary matrix. Normals use the inverse-transpose (correct under
    /// non-uniform scale), and a mirroring matrix flips the winding so faces stay front-facing.</summary>
    public Geometry Apply(Matrix4x4 m)
    {
        var p = CollectionsMarshal.AsSpan(Positions);
        for (int i = 0; i < p.Length; i++)
            p[i] = Vector3.Transform(p[i], m);

        Matrix4x4 nm = Matrix4x4.Invert(m, out var inv) ? Matrix4x4.Transpose(inv) : m;
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int i = 0; i < n.Length; i++)
        {
            var t = Vector3.TransformNormal(n[i], nm);
            float l = t.Length();
            n[i] = l > 1e-12f ? t / l : n[i];
        }
        if (m.GetDeterminant() < 0)
            FlipWindingOnly();
        return this;
    }

    /// <summary>Move the bounding-box centre to the origin (three.js <c>center()</c>).</summary>
    public Geometry Center()
    {
        if (VertexCount == 0)
            return this;
        return Translate(-GetBounds().Center);
    }

    /// <summary>Translate so the lowest point sits at <paramref name="y"/> (handy for props that
    /// should stand on the ground at their origin).</summary>
    public Geometry PlaceOnGround(float y = 0f)
    {
        if (VertexCount == 0)
            return this;
        return Translate(0, y - GetBounds().Min.Y, 0);
    }

    /// <summary>Axis-aligned bounds of the positions (zero box when empty).</summary>
    public Bounds GetBounds()
    {
        if (VertexCount == 0)
            return new Bounds(Vector3.Zero, Vector3.Zero);
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        foreach (var p in CollectionsMarshal.AsSpan(Positions))
        {
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        return new Bounds(min, max);
    }

    /// <summary>Bounding-box size.</summary>
    public Vector3 Size => GetBounds().Size;

    /// <summary>Reverse every triangle and negate every normal (three.js <c>BackSide</c>, or turning a
    /// sphere inside out for a sky dome).</summary>
    public Geometry FlipFaces()
    {
        FlipWindingOnly();
        var n = CollectionsMarshal.AsSpan(Normals);
        for (int i = 0; i < n.Length; i++)
            n[i] = -n[i];
        return this;
    }

    /// <summary>Append a back-facing copy of every triangle so the surface renders from both sides
    /// with correct lighting (leaf cards, flags, cloth) — unlike a double-sided material, the back
    /// gets its own outward normals.</summary>
    public Geometry MakeDoubleSided()
    {
        var back = Clone().FlipFaces();
        return Append(back);
    }

    private void FlipWindingOnly()
    {
        var idx = CollectionsMarshal.AsSpan(Indices);
        for (int i = 0; i + 2 < idx.Length; i += 3)
            (idx[i + 1], idx[i + 2]) = (idx[i + 2], idx[i + 1]);
    }

    // ── combining ───────────────────────────────────────────────────────────────────────────

    /// <summary>Deep copy.</summary>
    public Geometry Clone()
    {
        var g = new Geometry(VertexCount, Indices.Count);
        g.Positions.AddRange(Positions);
        g.Normals.AddRange(Normals);
        g.Uvs.AddRange(Uvs);
        g.Indices.AddRange(Indices);
        if (Colors != null)
            g.Colors = new List<Vector4>(Colors);
        g.Groups.AddRange(Groups);
        return g;
    }

    /// <summary>Append another geometry's vertices and triangles (optionally transformed first).
    /// If either side has colours the result has colours (white elsewhere).</summary>
    public Geometry Append(Geometry other, Matrix4x4? transform = null)
    {
        if (ReferenceEquals(other, this))
            other = other.Clone();
        if (transform.HasValue)
            other = other.Clone().Apply(transform.Value);
        int baseIndex = VertexCount;
        if (other.Colors != null)
            EnsureColors();
        Positions.AddRange(other.Positions);
        Normals.AddRange(other.Normals);
        Uvs.AddRange(other.Uvs);
        if (Colors != null)
        {
            if (other.Colors != null)
                Colors.AddRange(other.Colors);
            else
            for (int i = 0; i < other.VertexCount; i++)
                Colors.Add(Vector4.One);
        }
        int baseTri = Indices.Count;
        Indices.EnsureCapacity(Indices.Count + other.Indices.Count);
        foreach (int i in CollectionsMarshal.AsSpan(other.Indices))
            Indices.Add(i + baseIndex);
        foreach (var gr in other.Groups)
            Groups.Add(gr with
            {
                Start = gr.Start + baseTri
            });
        return this;
    }

    /// <summary>Combine several geometries into one new geometry (three.js
    /// <c>BufferGeometryUtils.mergeGeometries</c>). One mesh = one draw call.</summary>
    public static Geometry Merge(params Geometry[] parts)
    {
        int v = 0, i = 0;
        foreach (var p in parts)
        {
            v += p.VertexCount;
            i += p.Indices.Count;
        }
        var g = new Geometry(v, i);
        foreach (var p in parts)
            g.Append(p);
        return g;
    }

    /// <summary>Copy a GPU <see cref="Mesh"/>'s CPU data back into an editable geometry (e.g. a loaded
    /// .glb part you want to deform or recolour).</summary>
    public static Geometry FromMesh(Mesh mesh)
    {
        var data = mesh.VertexData;
        int stride = mesh.Stride, n = mesh.VertexCount, co = mesh.ColorOffset;
        var g = new Geometry(n, Math.Max(mesh.Indices16.Length, mesh.Indices32.Length));
        if (mesh.HasColors)
            g.EnsureColors();
        for (int v = 0; v < n; v++)
        {
            int o = v * stride;
            g.Positions.Add(new Vector3(data[o], data[o + 1], data[o + 2]));
            g.Normals.Add(new Vector3(data[o + 3], data[o + 4], data[o + 5]));
            g.Uvs.Add(new Vector2(data[o + 6], data[o + 7]));
            if (co >= 0)
                g.Colors!.Add(new Vector4(data[o + co], data[o + co + 1], data[o + co + 2], data[o + co + 3]));
        }
        if (mesh.Indices16.Length > 0)
        foreach (var x in mesh.Indices16)
            g.Indices.Add(x);
        else if (mesh.Indices32.Length > 0)
        foreach (var x in mesh.Indices32)
            g.Indices.Add((int)x);
        else
        for (int k = 0; k < n; k++)
            g.Indices.Add(k);
        return g;
    }

    // ── export ──────────────────────────────────────────────────────────────────────────────

    private Mesh? _cachedMesh;
    private ulong _cachedHash;

    /// <summary>Upload as a GPU <see cref="Mesh"/> (16-bit indices when it fits, else 32-bit; a
    /// colour attribute when <see cref="Colors"/> exist). Returns the SAME Mesh instance while the
    /// geometry's content is unchanged (checked by a content hash), so <c>w.Add(geo)</c> in a loop
    /// shares one buffer and instances into one draw call. Use <see cref="BuildMesh"/> to force a
    /// fresh, private Mesh. Needs the GL context (call from setup / Init onward).</summary>
    public Mesh ToMesh()
    {
        ulong h = ContentHash();
        if (_cachedMesh != null && h == _cachedHash)
            return _cachedMesh;
        _cachedMesh = BuildMesh();
        _cachedHash = h;
        return _cachedMesh;
    }

    /// <summary>Always build a new <see cref="Mesh"/> (never cached).</summary>
    public Mesh BuildMesh()
    {
        Validate();
        var verts = ToVertexArray();
        bool colors = Colors != null;
        if (VertexCount <= 65535)
        {
            var idx = new ushort[Indices.Count];
            var src = CollectionsMarshal.AsSpan(Indices);
            for (int i = 0; i < idx.Length; i++)
                idx[i] = (ushort)src[i];
            return new Mesh(verts, idx, skinned: false, colors: colors);
        }
        var idx32 = new uint[Indices.Count];
        var s32 = CollectionsMarshal.AsSpan(Indices);
        for (int i = 0; i < idx32.Length; i++)
            idx32[i] = (uint)s32[i];
        return new Mesh(verts, idx32, skinned: false, colors: colors);
    }

    /// <summary>A <see cref="MeshSpec"/> for <c>World.Add</c> (same mesh as <see cref="ToMesh"/>).</summary>
    public MeshSpec ToSpec() => new(ToMesh());

    /// <summary><c>w.Add(geometry)</c> — converts through <see cref="ToMesh"/>, so repeated adds of an
    /// unchanged geometry share one mesh.</summary>
    public static implicit operator MeshSpec(Geometry g) => new(g.ToMesh());

    /// <summary>Interleaved vertex floats in <see cref="Mesh"/> layout: pos(3) normal(3) uv(2)
    /// [+ rgba(4) when coloured].</summary>
    public float[] ToVertexArray()
    {
        int stride = Mesh.FloatsPerVertex + (Colors != null ? Mesh.ColorFloats : 0);
        var v = new float[VertexCount * stride];
        var p = CollectionsMarshal.AsSpan(Positions);
        var n = CollectionsMarshal.AsSpan(Normals);
        var t = CollectionsMarshal.AsSpan(Uvs);
        var c = Colors != null ? CollectionsMarshal.AsSpan(Colors) : default;
        for (int i = 0, o = 0; i < p.Length; i++, o += stride)
        {
            v[o] = p[i].X;
            v[o + 1] = p[i].Y;
            v[o + 2] = p[i].Z;
            v[o + 3] = n[i].X;
            v[o + 4] = n[i].Y;
            v[o + 5] = n[i].Z;
            v[o + 6] = t[i].X;
            v[o + 7] = t[i].Y;
            if (Colors != null)
            {
                v[o + 8] = c[i].X;
                v[o + 9] = c[i].Y;
                v[o + 10] = c[i].Z;
                v[o + 11] = c[i].W;
            }
        }
        return v;
    }

    /// <summary>Throw if the attribute lists disagree in length or an index is out of range — the
    /// mistakes hand-built geometry actually makes.</summary>
    public void Validate()
    {
        int n = Positions.Count;
        if (Normals.Count != n || Uvs.Count != n || (Colors != null && Colors.Count != n))
            throw new InvalidOperationException(
                $"Geometry: attribute counts differ (positions {n}, normals {Normals.Count}, uvs {Uvs.Count}, colors {Colors?.Count.ToString() ?? "-"}). Use AddVertex, which keeps them in step.");
        if (Indices.Count % 3 != 0)
            throw new InvalidOperationException($"Geometry: index count {Indices.Count} is not a multiple of 3.");
        foreach (int i in CollectionsMarshal.AsSpan(Indices))
            if ((uint)i >= (uint)n)
                throw new InvalidOperationException($"Geometry: index {i} out of range (vertex count {n}).");
    }

    private ulong ContentHash()
    {
        ulong h = 1469598103934665603UL;
        h = Mix(h, (ulong)Positions.Count);
        h = Mix(h, (ulong)Indices.Count);
        h = Mix(h, Colors != null ? 1UL : 0UL);
        h = HashSpan(h, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(Positions)));
        h = HashSpan(h, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(Normals)));
        h = HashSpan(h, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(Uvs)));
        h = HashSpan(h, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(Indices)));
        if (Colors != null)
            h = HashSpan(h, MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(Colors)));
        return h;

        static ulong Mix(ulong h, ulong x) => (h ^ x) * 1099511628211UL + (h >> 29);
        static ulong HashSpan(ulong h, ReadOnlySpan<byte> bytes)
        {
            var words = MemoryMarshal.Cast<byte, ulong>(bytes);
            foreach (var w in words)
                h = Mix(h, w);
            for (int i = words.Length * 8; i < bytes.Length; i++)
                h = Mix(h, bytes[i]);
            return h;
        }
    }

    // ── small shared helpers ────────────────────────────────────────────────────────────────

    internal static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        float l = v.Length();
        return l > 1e-12f ? v / l : fallback;
    }

    public override string ToString() => $"Geometry({VertexCount} verts, {TriangleCount} tris{(HasColors ? ", colors" : "")})";
}

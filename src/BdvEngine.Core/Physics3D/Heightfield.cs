// [wyrdmark-physics] Heightfield chunks for streamed, editable terrain. A chunk is one static body whose heightfield shape is
// built from a height array the terrain package already has (per-chunk height arrays, row-major). Prepare runs anywhere (a
// streaming worker: pure CPU, ~0.1 ms for 65×65); Add is a cheap main-thread call; edits (dig / raise / level) change the CPU copy
// and swap the body's shape IN PLACE (same body, same handle — what stands on it is woken and settles on the new ground).
using System.Numerics;
using JoltPhysicsSharp;

namespace BdvEngine.Physics3D;

/// <summary>
/// A square heightfield: <see cref="Samples"/> × <see cref="Samples"/> heights (row-major, <c>[z * Samples + x]</c>) every
/// <see cref="CellSize"/> metres from the min corner <see cref="Origin"/> (world X/Z; heights are world Y). A sample of
/// <see cref="Hole"/> leaves a hole (cave mouths, dungeon entrances). Thread-safe to read; <see cref="Prepare"/> on any thread.
/// <para>[wyrdmark-terrain] <see cref="Split"/>: how each cell is split into triangles — the same choice as the terrain the heights
/// come from (<c>TerrainData.Split</c>). Jolt's heightfield always splits along its own (x, z)–(x + 1, z + 1); an
/// <see cref="CellSplit.AntiDiagonal"/> field is therefore built as the samples turned a quarter turn about +Y inside a
/// rotated-translated decorator (a proper rotation: no mirror, no inside-out winding, normals up), which puts Jolt's
/// diagonal on the world's (x + 1, z)–(x, z + 1). The body stays at the world origin; <see cref="Heights"/>,
/// <see cref="HeightAt"/> and the triangulation tools keep world layout.</para>
/// </summary>
public sealed class HeightfieldData
{
    /// <summary>A height that makes no collision (Jolt's no-collision value).</summary>
    public const float Hole = float.MaxValue;
    public readonly Vector2 Origin;
    public readonly float CellSize;
    public readonly int Samples;
    public readonly float[] Heights;
    /// <summary>Vertical error allowed by Jolt's height compression (m). [wyrdmark-terrain] ≤ 0 = EXACT: the cells are built
    /// as a Jolt triangle mesh instead of a compressed heightfield (float heights as given: what collides is the CPU
    /// <see cref="HeightAt"/> to float precision — Jolt's heightfield stores at most 8 bits per sample, mm–cm on rough
    /// ground). Costs a few times the memory and build time of the compressed field (docs/native/terrain.md).</summary>
    public readonly float MaxError;
    /// <summary>[wyrdmark-terrain] True when built exact (<see cref="MaxError"/> ≤ 0).</summary>
    public bool Exact => MaxError <= 0;
    /// <summary>[wyrdmark-terrain] The cell triangulation (see the class summary).</summary>
    public readonly CellSplit Split;
    internal Shape? Shape;
    internal int Version;
    public float Size => CellSize * (Samples - 1);

    private HeightfieldData(Vector2 origin, float cell, int samples, float[] heights, float maxError, CellSplit split)
    {
        Origin = origin;
        CellSize = cell;
        Samples = samples;
        Heights = heights;
        MaxError = maxError;
        Split = split;
    }

    /// <summary>Copy the heights and build the collision shape (any thread). <paramref name="samples"/> per side (e.g. 33 for a
    /// 32 m chunk at 1 m); <paramref name="maxError"/> bounds Jolt's height compression; <paramref name="split"/> = the cell
    /// triangulation of the terrain the heights come from ([wyrdmark-terrain]).</summary>
    public static HeightfieldData Prepare(Vector2 origin, float cellSize, int samples, ReadOnlySpan<float> heights, float maxError = 0.002f,
                                          CellSplit split = CellSplit.Diagonal)
    {
        if (samples < 2 || heights.Length < samples * samples)
            throw new ArgumentException("[physics3d] heightfield: need samples × samples heights");
        var d = new HeightfieldData(origin, cellSize, samples, heights[..(samples * samples)].ToArray(), maxError, split);
        d.Build();
        return d;
    }

    /// <summary>The same chunk with a rectangle of samples replaced (the edit is built off the live chunk: any thread).
    /// <paramref name="x0"/>, <paramref name="z0"/>: first sample; <paramref name="w"/> × <paramref name="h"/> new heights row-major.</summary>
    public HeightfieldData WithEdit(int x0, int z0, int w, int h, ReadOnlySpan<float> heights)
    {
        var copy = new HeightfieldData(Origin, CellSize, Samples, (float[])Heights.Clone(), MaxError, Split) { Version = Version + 1 };
        copy.Write(x0, z0, w, h, heights);
        copy.Build();
        return copy;
    }

    internal void Write(int x0, int z0, int w, int h, ReadOnlySpan<float> heights)
    {
        for (int z = 0; z < h; z++)
        {
            int zz = z0 + z;
            if ((uint)zz >= (uint)Samples)
                continue;
            for (int x = 0; x < w; x++)
            {
                int xx = x0 + x;
                if ((uint)xx >= (uint)Samples)
                    continue;
                Heights[zz * Samples + xx] = heights[z * w + x];
            }
        }
    }

    internal unsafe void Build()
    {
        JoltRuntime.EnsureInit();
        var old = Shape;
        if (Exact)
            Shape = BuildMesh();
        else if (Split == CellSplit.AntiDiagonal)
            Shape = BuildTurned();
        else
        {
            var offset = new Vector3(Origin.X, 0, Origin.Y);
            var scale = new Vector3(CellSize, 1, CellSize);
            using var st = new HeightFieldShapeSettings(Heights.AsSpan(), in offset, in scale, (uint)Samples);
            st.BlockSize = 4;
            uint bits = st.CalculateBitsPerSampleForError(MaxError);
            st.BitsPerSample = Math.Clamp(bits, 1u, 8u);
            Shape = st.Create();
        }
        old?.Dispose();
    }

    /// <summary>[wyrdmark-terrain] The anti-diagonal field: the inner heightfield holds the samples turned a quarter turn
    /// (inner sample (sx, sz) = world sample (i = sz, j = n − 1 − sx)), its local origin at the chunk's +Z edge, inside a
    /// decorator rotated +90° about Y (inner x → world −z, inner z → world +x) and translated to <see cref="Origin"/>. Inner cell
    /// diagonal (sx, sz)–(sx + 1, sz + 1) lands on world (i, j)–(i + 1, j − 1): the (x + 1, z)–(x, z + 1) split. Local
    /// coordinates stay within the chunk (the rotation's float error scales with 32 m, not with the world position).</summary>
    private Shape BuildTurned()
    {
        int n = Samples;
        float c = CellSize;
        var turned = new float[n * n];
        for (int j = 0; j < n; j++)
            for (int i = 0; i < n; i++)
                turned[i * n + (n - 1 - j)] = Heights[j * n + i];
        var offset = new Vector3(-(n - 1) * c, 0, 0);
        var scale = new Vector3(c, 1, c);
        using var st = new HeightFieldShapeSettings(turned.AsSpan(), in offset, in scale, (uint)n);
        st.BlockSize = 4;
        uint bits = st.CalculateBitsPerSampleForError(MaxError);
        st.BitsPerSample = Math.Clamp(bits, 1u, 8u);
        var inner = st.Create();
        var pos = new Vector3(Origin.X, 0, Origin.Y);
        var rot = TurnAboutY;
        var outer = new RotatedTranslatedShape(in pos, in rot, inner);
        inner.Dispose();   // (the decorator holds its own reference)
        return outer;
    }
    /// <summary>[wyrdmark-terrain] The exact field: every cell as two triangles of the field's split (the same triangles as
    /// <see cref="ShapeGeometry.TriangulateField"/>, wound upward), vertices relative to <see cref="Origin"/> inside a translating
    /// decorator (small local coordinates: no precision lost far from the world origin). Holes drop their cells.</summary>
    private Shape BuildMesh()
    {
        int n = Samples;
        float c = CellSize;
        var verts = new Vector3[n * n];
        for (int j = 0; j < n; j++)
        for (int i = 0; i < n; i++)
        {
            float h = Heights[j * n + i];
            verts[j * n + i] = new Vector3(i * c, h == Hole ? 0 : h, j * c);
        }
        var tris = new List<IndexedTriangle>(2 * (n - 1) * (n - 1));
        var order = TerrainCell.Triangles(Split);   // corners 0 (x, z), 1 (x+1, z), 2 (x, z+1), 3 (x+1, z+1), counter-clockwise from above
        Span<int> k = stackalloc int[4];
        for (int j = 0; j < n - 1; j++)
            for (int i = 0; i < n - 1; i++)
            {
                k[0] = j * n + i;
                k[1] = k[0] + 1;
                k[2] = k[0] + n;
                k[3] = k[2] + 1;
                if (Heights[k[0]] == Hole || Heights[k[1]] == Hole || Heights[k[2]] == Hole || Heights[k[3]] == Hole)
                    continue;
                // counter-clockwise seen from above = (v1 − v0) × (v2 − v0) up = Jolt's front face
                for (int t = 0; t < 2; t++)
                {
                    int a = k[order[t * 3]], b = k[order[t * 3 + 1]], cc = k[order[t * 3 + 2]];
                    tris.Add(new IndexedTriangle(in a, in b, in cc, 0, 0));
                }
            }
        using var st = new MeshShapeSettings(verts.AsSpan(), System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tris));
        var inner = st.Create();
        var pos = new Vector3(Origin.X, 0, Origin.Y);
        var rot = Quaternion.Identity;
        var outer = new RotatedTranslatedShape(in pos, in rot, inner);
        inner.Dispose();
        return outer;
    }

    /// <summary>+90° about +Y (local x → world −z, local z → world +x).</summary>
    internal static readonly Quaternion TurnAboutY = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);

    /// <summary>Height at a world point (the same triangles Jolt collides with; NaN outside or over a hole). Thread-safe.</summary>
    public float HeightAt(float x, float z)
    {
        float fx = (x - Origin.X) / CellSize, fz = (z - Origin.Y) / CellSize;
        int n = Samples;
        if (fx < 0 || fz < 0 || fx > n - 1 || fz > n - 1)
            return float.NaN;
        int ix = Math.Min((int)fx, n - 2), iz = Math.Min((int)fz, n - 2);
        float u = fx - ix, v = fz - iz;
        float h00 = Heights[iz * n + ix], h10 = Heights[iz * n + ix + 1], h01 = Heights[(iz + 1) * n + ix], h11 = Heights[(iz + 1) * n + ix + 1];
        if (h00 == Hole || h10 == Hole || h01 == Hole || h11 == Hole)
            return float.NaN;
        // [wyrdmark-terrain] the cell split this field collides with (TerrainCell: the same expression as the terrain's queries)
        return TerrainCell.Height(Split, h00, h10, h01, h11, u, v);
    }
}

/// <summary>A heightfield chunk in a world (its body is static, group <see cref="CollisionGroups.Terrain"/> by default).</summary>
public readonly record struct HeightfieldHandle(BodyHandle Body)
{
    public bool IsValid => Body.IsValid;
}

public sealed partial class PhysicsWorld3D
{
    private readonly Dictionary<uint, HeightfieldData> _fields = new();

    /// <summary>Add a prepared chunk (main/stepping thread): a static body at the world origin carrying the heightfield.</summary>
    public HeightfieldHandle AddHeightfield(HeightfieldData data, uint group = CollisionGroups.Terrain, float friction = 0.9f, ulong userData = 0, object? owner = null)
    {
        if (data.Shape == null)
            data.Build();
        var shape = new PhysicsShape(data.Shape!, ShapeKind3D.Heightfield) { Geometry = ShapeGeometry.Field(data) };   // [wyrdmark-nav] geometry
        var b = CreateBody(RigidBodyDesc.Static(shape, Vector3.Zero, null, group) with
        {
            Friction = friction,
            Restitution = 0,
            UserData = userData,
            Owner = owner
        });
        Rec[b.Index].Flags |= BodyFlags.Heightfield;
        _fields[b.Raw] = data;
        Stats.Heightfields = _fields.Count;
        return new HeightfieldHandle(b);
    }

    public void RemoveHeightfield(HeightfieldHandle h)
    {
        if (!_fields.Remove(h.Body.Raw))
            return;
        RemoveBody(h.Body);
        Stats.Heightfields = _fields.Count;
    }

    public HeightfieldData? GetHeightfield(HeightfieldHandle h) => _fields.TryGetValue(h.Body.Raw, out var d) ? d : null;

    /// <summary>Edit a rectangle of samples in place (dig, raise, level, flatten under a building): the CPU copy changes, the shape
    /// is rebuilt (~0.1 ms for a 65² chunk) and swapped on the same body; bodies above the edit wake up.</summary>
    public void EditHeightfield(HeightfieldHandle h, int x0, int z0, int w, int d, ReadOnlySpan<float> heights)
    {
        if (!_fields.TryGetValue(h.Body.Raw, out var data))
            return;
        data.Write(x0, z0, w, d, heights);
        data.Build();
        data.Version++;
        SwapField(h, data, x0, z0, w, d);
    }

    /// <summary>Swap in a chunk prepared elsewhere (<see cref="HeightfieldData.WithEdit"/> or a fresh <see cref="HeightfieldData.Prepare"/>
    /// on a worker): same body, new ground. Main/stepping thread.</summary>
    public void ReplaceHeightfield(HeightfieldHandle h, HeightfieldData data)
    {
        if (!_fields.ContainsKey(h.Body.Raw))
            return;
        if (data.Shape == null)
            data.Build();
        _fields[h.Body.Raw] = data;
        SwapField(h, data, 0, 0, data.Samples, data.Samples);
    }

    private void SwapField(HeightfieldHandle h, HeightfieldData data, int x0, int z0, int w, int d)
    {
        var id = h.Body.Id;
        var s = data.Shape!;
        BI.SetShape(in id, in s, false, Activation.DontActivate);
        Rec[h.Body.Index].Shape = new PhysicsShape(s, ShapeKind3D.Heightfield) { Geometry = ShapeGeometry.Field(data) };   // [wyrdmark-nav] geometry
        BI.InvalidateContactCache(in id);
        // wake what rests on the edited rectangle (with a margin: things leaning on the slope that changed)
        float cs = data.CellSize, m = 2;
        var min = new Vector3(data.Origin.X + x0 * cs - m, -1e5f, data.Origin.Y + z0 * cs - m);
        var max = new Vector3(data.Origin.X + (x0 + w) * cs + m, 1e5f, data.Origin.Y + (z0 + d) * cs + m);
        WakeInBox(min, max);
        WakeCharactersIn(min, max);
        StaticChanged?.Invoke(this, h.Body, min with
        {
            Y = -1e5f
        }, max with
        {
            Y = 1e5f
        });   // [wyrdmark-nav] the ground changed here
    }

    private void ClearHeightfields()
    {
        foreach (var k in _fields.Keys.ToArray())
            RemoveHeightfield(new HeightfieldHandle(new BodyHandle(k)));
    }
}

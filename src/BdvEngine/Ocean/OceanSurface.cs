// [wyrdmark-ocean] The ocean's geometry: a CDLOD quadtree of fixed-in-world patches, morphing smoothly between levels,
// drawn as ONE instanced draw of a 16×16 patch grid; the vertex shader displaces it with the FFT cascades.
using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-ocean] CDLOD (Strugar 2009) for the sea: a quadtree over a 2^k-metre root (3×3 roots around the camera, so the
/// sea reaches the horizon in every direction), each selected node drawn as up to four quadrant instances of one 16×16 grid.
/// Vertices sit at fixed world positions (no swimming), and odd vertices morph onto their even neighbours towards the end of
/// each level's range, so levels meet without cracks or pops. Nodes outside the camera frustum (with the waves' vertical
/// reach) are not drawn. Selection: ~20–60 µs per frame on the main thread, allocation-free.
/// </summary>
internal sealed class OceanSurface
{
    public const int Grid = 16;               // quads per quadrant side
    public const int Levels = 14;
    public const int Capacity = 4096;
    /// <summary>Vertex spacing of level 0 (m).</summary>
    public float FinestSpacing = 0.25f;
    /// <summary>LOD range of a level / its node size: higher = denser far away.</summary>
    public float RangeScale = 2.4f;

    public readonly Mesh Mesh;
    public readonly InstancedMeshComponent Instances;
    public readonly MeshAttribute Patch;
    public readonly Vector4[] LodRanges = new Vector4[16];
    public int Count
    {
        get; private set;
    }
    public int Nodes
    {
        get; private set;
    }

    private Frustum _frustum;
    private OceanDryTest? _dryNear, _dryFar;
    private float _dryMargin;
    /// <summary>Patches culled as dry land this frame (stats).</summary>
    public int DryCulled
    {
        get; private set;
    }
    /// <summary>[ocean4] Patches hidden behind the land this frame (stats).</summary>
    public int Hidden
    {
        get; private set;
    }
    private Vector3 _cam;
    private float _yMin, _yMax;
    private readonly float[] _range = new float[Levels + 1];

    public OceanSurface(Material material)
    {
        int v = Grid + 1;
        var verts = new float[v * v * 8];
        for (int z = 0; z < v; z++)
            for (int x = 0; x < v; x++)
            {
                int o = (z * v + x) * 8;
                verts[o] = x;
                verts[o + 1] = 0;
                verts[o + 2] = z;
                verts[o + 3] = 0;
                verts[o + 4] = 1;
                verts[o + 5] = 0;
                verts[o + 6] = x / (float)Grid;
                verts[o + 7] = z / (float)Grid;
            }
        var idx = new ushort[Grid * Grid * 6];
        int k = 0;
        for (int z = 0; z < Grid; z++)
            for (int x = 0; x < Grid; x++)
            {
                ushort a = (ushort)(z * v + x), b = (ushort)(a + 1), c = (ushort)(a + v), d = (ushort)(c + 1);
                // alternate the diagonal so the morph collapses symmetric triangles
                if (((x + z) & 1) == 0)
                {
                    idx[k++] = a;
                    idx[k++] = c;
                    idx[k++] = b;
                    idx[k++] = b;
                    idx[k++] = c;
                    idx[k++] = d;
                }
                else
                {
                    idx[k++] = a;
                    idx[k++] = c;
                    idx[k++] = d;
                    idx[k++] = a;
                    idx[k++] = d;
                    idx[k++] = b;
                }
            }
        Mesh = new Mesh(verts, idx) { FrustumCulled = false };
        Mesh.SetBounds(new Vector3(-1e6f), new Vector3(1e6f));
        Instances = new InstancedMeshComponent(Mesh, material, Capacity) { FrustumCulled = false };
        for (int i = 0; i < Capacity; i++)
            Instances.SetMatrixAt(i, Matrix4x4.Identity);
        Patch = Instances.SetInstanceAttribute("aPatch", 4);
        Instances.Count = 0;
    }

    private float NodeSize(int level) => FinestSpacing * Grid * 2 * (1 << level);

    /// <summary>Select this frame's patches for a camera (view-projection for culling) and a vertical wave reach.</summary>
    public void Select(Vector3 camera, in Matrix4x4 viewProj, float seaLevel, float waveReach, OceanDryTest? dryNear = null, OceanDryTest? dryFar = null, OceanHorizon? horizon = null, float maxDistance = float.PositiveInfinity)
    {
        _maxDist = maxDistance;
        _cam = camera;
        _frustum = new Frustum(viewProj);
        // [wyrdmark-ocean] land: a patch whose ground stands above the sea by more than the waves reach (+ the waterline's
        // wet edge) everywhere under it is not drawn
        _dryNear = dryNear;
        _dryFar = dryFar;
        _dryMargin = waveReach + 0.75f;
        DryCulled = 0;
        _yMin = seaLevel - waveReach;
        _yMax = seaLevel + waveReach;
        for (int l = 0; l <= Levels; l++)
            _range[l] = NodeSize(l) * RangeScale;
        for (int l = 0; l < 16; l++)
        {
            int ll = Math.Min(l, Levels);
            float r = _range[ll], prev = ll == 0 ? 0 : _range[ll - 1];
            // morph over the last third of the level's own band (Strugar's 0.66), ending a hair inside the range
            LodRanges[l] = new Vector4(prev + (r - prev) * 0.62f, r * 0.96f, 0, 0);
        }
        Count = 0;
        Nodes = 0;
        float root = NodeSize(Levels - 1);
        float rx = MathF.Floor(camera.X / root) * root, rz = MathF.Floor(camera.Z / root) * root;
        for (int j = -1; j <= 1; j++)
            for (int i = -1; i <= 1; i++)
            {
                float x0 = rx + i * root, z0 = rz + j * root;
                if (!Node(x0, z0, Levels - 1))
                    AddNode(x0, z0, Levels - 1, 15);
            }
        // [ocean4] drop the patches the land hides from the camera (all of their water behind the hills)
        Hidden = 0;
        if (horizon is { Valid: true } && Count > 0)
        {
            var d = Patch.Data;
            int w = 0;
            for (int i = 0; i < Count; i++)
            {
                float x0 = d[i * 4], z0 = d[i * 4 + 1], sz = d[i * 4 + 2] * Grid;
                if (horizon.Hidden(x0, z0, x0 + sz, z0 + sz, seaLevel + waveReach))
                {
                    Hidden++;
                    continue;
                }
                if (w != i)
                {
                    d[w * 4] = d[i * 4];
                    d[w * 4 + 1] = d[i * 4 + 1];
                    d[w * 4 + 2] = d[i * 4 + 2];
                    d[w * 4 + 3] = d[i * 4 + 3];
                }
                w++;
            }
            Count = w;
        }
        Instances.Count = Count;
        // [ocean4] no upload with nothing to draw. (A partial MarkDirtyRange upload was tried: on WebGPU a sub-range write into a
        // buffer the open encoder already used flushes that encoder, where the whole-buffer write orphans it — kept whole.)
        if (Count > 0)
            Patch.MarkDirty();
    }

    private bool InRange(float x0, float z0, float size, float range)
    {
        float dx = MathF.Max(MathF.Max(x0 - _cam.X, 0), _cam.X - (x0 + size));
        float dz = MathF.Max(MathF.Max(z0 - _cam.Z, 0), _cam.Z - (z0 + size));
        float dy = MathF.Max(MathF.Max(_yMin - _cam.Y, 0), _cam.Y - _yMax);
        return dx * dx + dy * dy + dz * dz <= range * range;
    }

    private float _maxDist = float.PositiveInfinity;

    /// <summary>[ocean4] In view: beyond the camera's far plane nothing is drawn, and a big square is tested as its quarters (a
    /// plane-by-plane box test passes huge boxes that only straddle two side planes — the far roots of the ring)</summary>
    private bool InView(float x0, float z0, float size, int depth = 0)
    {
        float dx = MathF.Max(MathF.Max(x0 - _cam.X, 0), _cam.X - (x0 + size));
        float dz = MathF.Max(MathF.Max(z0 - _cam.Z, 0), _cam.Z - (z0 + size));
        float dy = MathF.Max(MathF.Max(_yMin - _cam.Y, 0), _cam.Y - _yMax);
        if (dx * dx + dy * dy + dz * dz > _maxDist * _maxDist)
            return false;
        if (!Visible(x0, z0, size))
            return false;
        if (size <= 512f || depth >= 3)
            return true;
        float h = size * 0.5f;
        return InView(x0, z0, h, depth + 1) || InView(x0 + h, z0, h, depth + 1) || InView(x0, z0 + h, h, depth + 1) || InView(x0 + h, z0 + h, h, depth + 1);
    }

    private bool Visible(float x0, float z0, float size) =>
        _frustum.Intersects(new Bounds(new Vector3(x0, _yMin, z0), new Vector3(x0 + size, _yMax, z0 + size)));

    /// <summary>Strugar's LODSelect: false = this node is out of its level's range (the parent draws the area).</summary>
    private bool Node(float x0, float z0, int level)
    {
        float size = NodeSize(level);
        if (!InRange(x0, z0, size, _range[level]))
            return false;
        if (!InView(x0, z0, size))
            return true;
        if (Dry(x0, z0, size))
        {
            DryCulled++;
            return true;
        }
        Nodes++;
        if (level == 0 || !InRange(x0, z0, size, _range[level - 1]))
        {
            AddNode(x0, z0, level, 15);
            return true;
        }
        float h = size * 0.5f;
        int mask = 0;
        if (!Node(x0, z0, level - 1))
            mask |= 1;
        if (!Node(x0 + h, z0, level - 1))
            mask |= 2;
        if (!Node(x0, z0 + h, level - 1))
            mask |= 4;
        if (!Node(x0 + h, z0 + h, level - 1))
            mask |= 8;
        if (mask != 0)
            AddNode(x0, z0, level, mask);
        return true;
    }

    /// <summary>[wyrdmark-ocean] The square lies on land (the near map where it covers the square, else the far one).</summary>
    private bool Dry(float x0, float z0, float size)
    {
        if (_dryNear != null && _dryNear.Covers(x0, z0, x0 + size, z0 + size))
            return _dryNear.Dry(x0, z0, x0 + size, z0 + size, _dryMargin);
        if (_dryFar != null && _dryFar.Covers(x0, z0, x0 + size, z0 + size))
            return _dryFar.Dry(x0, z0, x0 + size, z0 + size, _dryMargin);
        return false;
    }

    /// <summary>The quadrants of a node in <paramref name="mask"/> as instances of this level.</summary>
    private void AddNode(float x0, float z0, int level, int mask)
    {
        float size = NodeSize(level), h = size * 0.5f, spacing = h / Grid;
        var d = Patch.Data;
        for (int q = 0; q < 4; q++)
        {
            if ((mask & (1 << q)) == 0)
                continue;
            float qx = x0 + ((q & 1) != 0 ? h : 0), qz = z0 + ((q & 2) != 0 ? h : 0);
            if (InView(qx, qz, h) && !Dry(qx, qz, h))
            {
                if (Count >= Capacity)
                    return;
                int o = Count * 4;
                d[o] = qx;
                d[o + 1] = qz;
                d[o + 2] = spacing;
                d[o + 3] = level;
                Count++;
            }
        }
    }
}

/// <summary>[wyrdmark-ocean] Conservative "is this square dry land?" over an <see cref="OceanShoreMap"/>: a pyramid of the
/// deepest water per block (the bilinear surface between texels never exceeds its corner texels), so a square of any size is
/// answered from at most 3×3 blocks. Rebuilt when the map's <see cref="OceanShoreMap.Version"/> changes.</summary>
public sealed class OceanDryTest
{
    private readonly List<float[]> _lv = new();
    private readonly List<(int w, int h)> _dim = new();
    private OceanShoreMap? _map;
    private int _version = -1;

    /// <summary>Bind / refresh for <paramref name="map"/> (cheap when unchanged).</summary>
    public void Update(OceanShoreMap map)
    {
        if (map == _map && map.Version == _version)
            return;
        _map = map;
        _version = map.Version;
        _lv.Clear();
        _dim.Clear();
        int w = map.Width, h = map.Height;
        var cur = (float[])map.Depth.Clone();
        _lv.Add(cur);
        _dim.Add((w, h));
        while (w > 1 || h > 1)
        {
            int nw = (w + 1) / 2, nh = (h + 1) / 2;
            var nx = new float[nw * nh];
            for (int j = 0; j < nh; j++)
                for (int i = 0; i < nw; i++)
                {
                    float m = float.MinValue;
                    for (int dj = 0; dj < 2; dj++)
                        for (int di = 0; di < 2; di++)
                        {
                            int x = Math.Min(i * 2 + di, w - 1), z = Math.Min(j * 2 + dj, h - 1);
                            m = MathF.Max(m, cur[z * w + x]);
                        }
                    nx[j * nw + i] = m;
                }
            _lv.Add(nx);
            _dim.Add((nw, nh));
            cur = nx;
            w = nw;
            h = nh;
        }
    }

    /// <summary>The map's texels span the square (outside it the depth is the map's open-water default).</summary>
    public bool Covers(float x0, float z0, float x1, float z1)
    {
        var m = _map;
        if (m == null)
            return false;
        return x0 >= m.Origin.X && z0 >= m.Origin.Y && x1 <= m.Origin.X + (m.Width - 1) * m.CellSize && z1 <= m.Origin.Y + (m.Height - 1) * m.CellSize;
    }

    /// <summary>The deepest water over the square (diagnostics).</summary>
    public float Deepest(float x0, float z0, float x1, float z1)
    {
        var m = _map!;
        int i0 = Math.Max(0, (int)MathF.Floor((x0 - m.Origin.X) / m.CellSize)), i1 = Math.Min(m.Width - 1, (int)MathF.Ceiling((x1 - m.Origin.X) / m.CellSize));
        int j0 = Math.Max(0, (int)MathF.Floor((z0 - m.Origin.Y) / m.CellSize)), j1 = Math.Min(m.Height - 1, (int)MathF.Ceiling((z1 - m.Origin.Y) / m.CellSize));
        float d = float.MinValue;
        for (int j = j0; j <= j1; j++)
        for (int i = i0; i <= i1; i++)
            d = MathF.Max(d, m.Depth[j * m.Width + i]);
        return d;
    }

    /// <summary>Every point of the square is land at least <paramref name="margin"/> above the sea (deepest water &lt; −margin).</summary>
    public bool Dry(float x0, float z0, float x1, float z1, float margin)
    {
        var m = _map!;
        int i0 = Math.Max(0, (int)MathF.Floor((x0 - m.Origin.X) / m.CellSize)), i1 = Math.Min(m.Width - 1, (int)MathF.Ceiling((x1 - m.Origin.X) / m.CellSize));
        int j0 = Math.Max(0, (int)MathF.Floor((z0 - m.Origin.Y) / m.CellSize)), j1 = Math.Min(m.Height - 1, (int)MathF.Ceiling((z1 - m.Origin.Y) / m.CellSize));
        int span = Math.Max(i1 - i0, j1 - j0) + 1, k = 0;
        while ((span >> k) > 2 && k < _lv.Count - 1)
            k++;
        var a = _lv[k];
        var (w, _) = _dim[k];
        for (int j = j0 >> k; j <= j1 >> k; j++)
            for (int i = i0 >> k; i <= i1 >> k; i++)
                if (a[j * w + i] >= -margin)
                    return false;
        return true;
    }
}

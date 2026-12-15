using System.Numerics;
using System.Runtime.CompilerServices;

namespace BdvEngine;

/// <summary>A point on a surface from <see cref="SurfaceSampler"/>.</summary>
public readonly record struct SurfaceSample(Vector3 Position, Vector3 Normal, Vector3 FaceNormal, Vector2 Uv, Vector4 Color, int Triangle);

/// <summary>
/// Uniformly random points on a triangle mesh, optionally weighted (three.js <c>MeshSurfaceSampler</c> behaviour: each
/// triangle is chosen in proportion to its area × the sum of its vertex weights, then a point is spread uniformly over
/// it). Native design: the triangle choice is an O(1) alias table (Vose) instead of a binary search, sampling is
/// stateless — sample i of seed s is a pure function of (s, i) — so thousands of samples fill in parallel and the same
/// seed always gives the same points.
/// <code>
/// var sampler = new SurfaceSampler(corpseGeometry);
/// Span&lt;SurfaceSample&gt; flies = stackalloc SurfaceSample[64];
/// sampler.Sample(flies, seed: 7);
/// </code>
/// </summary>
public sealed class SurfaceSampler
{
    private readonly Vector3[] _p, _n; private readonly Vector2[] _uv; private readonly Vector4[]? _c; private readonly int[] _idx;
    private readonly float[] _prob; private readonly int[] _alias;

    public int TriangleCount => _prob.Length;
    /// <summary>Total (weighted) area sampled from.</summary>
    public float TotalWeight
    {
        get;
    }

    /// <param name="vertexWeight">Optional per-vertex weight (a mask, a painted density): a triangle's share is its area ×
    /// the sum of its three vertices' weights.</param>
    public SurfaceSampler(Geometry g, Func<int, float>? vertexWeight = null)
        : this(g.Positions.ToArray(), g.Normals.ToArray(), g.Uvs.ToArray(), g.Colors?.ToArray(), g.Indices.ToArray(), vertexWeight) { }

    /// <summary>Sample a renderable mesh (its drawn range).</summary>
    public SurfaceSampler(Mesh mesh, Func<int, float>? vertexWeight = null)
        : this(Read(mesh, 0), Read(mesh, 3), ReadUv(mesh), mesh.HasColors ? ReadColor(mesh) : null, Raycaster.ReadIndices(mesh), vertexWeight) { }

    private SurfaceSampler(Vector3[] p, Vector3[] n, Vector2[] uv, Vector4[]? c, int[] idx, Func<int, float>? weight)
    {
        _p = p;
        _n = n;
        _uv = uv;
        _c = c;
        _idx = idx;
        int nt = idx.Length / 3;
        var w = new double[nt];
        double total = 0;
        for (int t = 0; t < nt; t++)
        {
            int a = idx[t * 3], b = idx[t * 3 + 1], cc = idx[t * 3 + 2];
            double area = 0.5 * Vector3.Cross(p[b] - p[a], p[cc] - p[a]).Length();
            if (weight != null)
                area *= weight(a) + weight(b) + weight(cc);
            w[t] = Math.Max(0, area);
            total += w[t];
        }
        TotalWeight = (float)total;
        // Vose's alias method
        _prob = new float[nt];
        _alias = new int[nt];
        if (nt == 0 || total <= 0)
            return;
        var scaled = new double[nt];
        var small = new Stack<int>();
        var large = new Stack<int>();
        for (int t = nt - 1; t >= 0; t--)
        {
            scaled[t] = w[t] * nt / total;
            (scaled[t] < 1 ? small : large).Push(t);
        }
        while (small.Count > 0 && large.Count > 0)
        {
            int s = small.Pop(), l = large.Pop();
            _prob[s] = (float)scaled[s];
            _alias[s] = l;
            scaled[l] = scaled[l] + scaled[s] - 1;
            (scaled[l] < 1 ? small : large).Push(l);
        }
        while (large.Count > 0)
        {
            int l = large.Pop();
            _prob[l] = 1;
            _alias[l] = l;
        }
        while (small.Count > 0)
        {
            int s = small.Pop();
            _prob[s] = 1;
            _alias[s] = s;
        }
    }

    /// <summary>Sample <paramref name="index"/> of the stream <paramref name="seed"/> (pure: the same pair, the same point).</summary>
    public SurfaceSample Sample(int seed, int index)
    {
        ulong h = Mix((ulong)(uint)seed << 32 ^ (uint)index ^ 0x9E3779B97F4A7C15UL);
        float r0 = U01(ref h), r1 = U01(ref h), r2 = U01(ref h), r3 = U01(ref h);
        return Sample(r0, r1, r2, r3);
    }

    /// <summary>Fill <paramref name="output"/> with samples 0…n−1 of stream <paramref name="seed"/>.</summary>
    public void Sample(Span<SurfaceSample> output, int seed = 0)
    {
        for (int i = 0; i < output.Length; i++)
            output[i] = Sample(seed, i);
    }

    /// <summary>Fill a large array in parallel (same result as the serial overload).</summary>
    public void SampleParallel(SurfaceSample[] output, int seed = 0)
        => Parallel.For(0, (output.Length + 4095) / 4096, c =>
        {
            int s = c * 4096, e = Math.Min(output.Length, s + 4096);
            for (int i = s; i < e; i++)
                output[i] = Sample(seed, i);
        });

    /// <summary>A sample from four uniform numbers in [0, 1): triangle choice (two) and the point on it (two).</summary>
    public SurfaceSample Sample(float rTri, float rAlias, float u, float v)
    {
        int nt = _prob.Length;
        if (nt == 0 || TotalWeight <= 0)
            return default;
        int t = Math.Min(nt - 1, (int)(rTri * nt));
        if (rAlias >= _prob[t])
            t = _alias[t];
        if (u + v > 1)
        {
            u = 1 - u;
            v = 1 - v;
        }
        int a = _idx[t * 3], b = _idx[t * 3 + 1], c = _idx[t * 3 + 2];
        float w0 = 1 - u - v;
        var pos = _p[a] * w0 + _p[b] * u + _p[c] * v;
        var fn = Vector3.Cross(_p[b] - _p[a], _p[c] - _p[a]);
        fn = fn.LengthSquared() > 0 ? Vector3.Normalize(fn) : Vector3.UnitY;
        var sn = _n[a] * w0 + _n[b] * u + _n[c] * v;
        sn = sn.LengthSquared() > 0 ? Vector3.Normalize(sn) : fn;
        var col = _c != null ? _c[a] * w0 + _c[b] * u + _c[c] * v : Vector4.One;
        return new SurfaceSample(pos, sn, fn, _uv[a] * w0 + _uv[b] * u + _uv[c] * v, col, t);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float U01(ref ulong s)
    {
        s = Mix(s + 0x9E3779B97F4A7C15UL);
        return (s >> 40) * (1f / (1 << 24));
    }

    private static Vector3[] Read(Mesh m, int off)
    {
        var d = m.VertexData;
        int st = m.Stride;
        var r = new Vector3[m.VertexCount];
        for (int v = 0; v < r.Length; v++)
            r[v] = new Vector3(d[v * st + off], d[v * st + off + 1], d[v * st + off + 2]);
        return r;
    }
    private static Vector2[] ReadUv(Mesh m)
    {
        var d = m.VertexData;
        int st = m.Stride;
        var r = new Vector2[m.VertexCount];
        for (int v = 0; v < r.Length; v++)
            r[v] = new Vector2(d[v * st + 6], d[v * st + 7]);
        return r;
    }
    private static Vector4[] ReadColor(Mesh m)
    {
        var d = m.VertexData;
        int st = m.Stride, co = m.ColorOffset;
        var r = new Vector4[m.VertexCount];
        for (int v = 0; v < r.Length; v++)
            r[v] = new Vector4(d[v * st + co], d[v * st + co + 1], d[v * st + co + 2], d[v * st + co + 3]);
        return r;
    }
}

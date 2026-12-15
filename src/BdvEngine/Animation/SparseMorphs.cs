using System.Numerics;

namespace BdvEngine;

/// <summary>
/// [malleus-people] Sparse morph targets on the GPU — three.js <c>geometry.morphAttributes</c> + <c>morphTargetInfluences</c>,
/// built the native way. three stores every morph DENSELY (one position + one normal delta per vertex per morph, a
/// morph texture of vertices × morphs × 2 texels) and its vertex shader loops over every morph for every vertex. Faces move
/// locally: here each vertex lists only the morphs that move it or turn its normal — a contiguous run of
/// (Δposition, morph index) + (Δnormal) entries in one half-float data texture — so memory is the number of real deltas and
/// the shader runs only those (a MALLEUS head, 17.4k vertices × 41 morphs, ~230k deltas: 3.6 MB here vs 22.8 MB as three's dense
/// morph texture, plus 17 MB of dense JS arrays; ~14 entries per skin vertex on average).
///
/// <para>Use (any surface lane: static / skinned / instanced, the shadow pass too — through a <see cref="SurfaceHook"/>):</para>
/// <code>
/// var b = new SparseMorphs.Builder(vertexCount, morphCount); b.Add(v, morph, dPos, dNormal); …; var sm = b.Build();   // any thread
/// mesh.SetAttribute(SparseMorphs.Attribute, sm.Ranges, 2);          // per-vertex (first entry, count)
/// var tex = sm.CreateTexture("head.morphs");                          // main thread
/// var hook = new SurfaceHook("mine") { Attributes = SparseMorphs.AttributeDecl, Uniforms = SparseMorphs.Uniforms(morphCount),
///                                      VertexHelpers = SparseMorphs.VertexHelpers, Vertex = SparseMorphs.VertexCall };
/// material.Set(SparseMorphs.TextureUniform, tex).Set(SparseMorphs.WeightsUniform, weights, SparseMorphs.WeightVec4s(morphCount));
/// weights[m >> 2][m &amp; 3] = influence;                              // per frame, by reference: no allocation
/// </code>
/// Meshes without the attribute read (0, 0): no morphs, no cost. LOD meshes compacted from the full one keep their vertices'
/// runs (<see cref="RangesFor"/>), sharing the one texture.
/// </summary>
public sealed class SparseMorphs
{
    /// <summary>Texture width in texels (2 per entry).</summary>
    public const int TexWidth = 2048;
    /// <summary>The per-vertex attribute (vec2: first entry, count).</summary>
    public const string Attribute = "bdvMorph";
    public const string AttributeDecl = "vec2 bdvMorph;";
    public const string TextureUniform = "bdvMorphTex";
    public const string WeightsUniform = "bdvMorphW";

    public int VertexCount
    {
        get;
    }
    public int MorphCount
    {
        get;
    }
    public int EntryCount
    {
        get;
    }
    /// <summary>Per vertex (first entry, count), as floats for the vertex attribute.</summary>
    public float[] Ranges
    {
        get;
    }
    /// <summary>Per entry 8 floats: Δx Δy Δz morph · Δnx Δny Δnz 0.</summary>
    public float[] Entries
    {
        get;
    }

    private SparseMorphs(int nv, int nm, float[] ranges, float[] entries)
    {
        VertexCount = nv;
        MorphCount = nm;
        Ranges = ranges;
        Entries = entries;
        EntryCount = entries.Length / 8;
    }

    /// <summary>vec4s of the weights uniform for <paramref name="morphCount"/> morphs.</summary>
    public static int WeightVec4s(int morphCount) => Math.Max(1, (morphCount + 3) / 4);
    /// <summary>Hook uniforms (the data texture + the weights array).</summary>
    public static string Uniforms(int morphCount) => $"uniform highp sampler2D {TextureUniform};\nuniform vec4 {WeightsUniform}[{WeightVec4s(morphCount)}];";
    /// <summary>Hook vertex helper: adds the weighted deltas of the vertex's run to the object-space position and normal.</summary>
    public const string VertexHelpers = @"
void bdvApplyMorphs(inout vec3 p, inout vec3 nrm) {
    int first = int(bdvMorph.x + 0.5), n = int(bdvMorph.y + 0.5);
    for (int k = 0; k < n; k++) {
        int t = (first + k) * 2;
        ivec2 c = ivec2(t % 2048, t / 2048);
        vec4 a = texelFetch(bdvMorphTex, c, 0);
        vec4 b = texelFetch(bdvMorphTex, ivec2(c.x + 1, c.y), 0);
        int mi = int(a.w + 0.5);
        float w = bdvMorphW[mi >> 2][mi & 3];
        p += a.xyz * w;
        nrm += b.xyz * w;
    }
}
";
    /// <summary>Hook vertex code (object space, before skinning).</summary>
    public const string VertexCall = "bdvApplyMorphs(pos, normal);";

    /// <summary>Texture rows needed.</summary>
    public int TexHeight => Math.Max(1, (EntryCount * 2 + TexWidth - 1) / TexWidth);
    /// <summary>GPU bytes of the data texture (RGBA16F).</summary>
    public long GpuBytes => (long)TexWidth * TexHeight * 8;

    /// <summary>The data texture (RGBA16F 2D, nearest, no mipmaps; 2 texels per entry). Main thread.</summary>
    public Texture CreateTexture(string name)
    {
        int h = TexHeight;
        var data = new float[TexWidth * h * 4];
        Array.Copy(Entries, data, Entries.Length);
        return Texture.CreateData(name, TexWidth, h, data, TextureFormat.RGBA, halfFloat: true,
                                  options: new TextureOptions { Mipmaps = false, Smooth = false, Wrap = TextureWrap.Clamp, Anisotropy = 1 }, register: false);
    }

    /// <summary>The ranges of a subset / reordering of the vertices (a compacted LOD): <paramref name="newToOld"/>[i] = the
    /// source vertex of new vertex i. The entries (and the texture) are shared.</summary>
    public float[] RangesFor(ReadOnlySpan<int> newToOld)
    {
        var r = new float[newToOld.Length * 2];
        for (int i = 0; i < newToOld.Length; i++)
        {
            int o = newToOld[i];
            r[i * 2] = Ranges[o * 2];
            r[i * 2 + 1] = Ranges[o * 2 + 1];
        }
        return r;
    }

    /// <summary>CPU evaluation of one vertex (tests, picking): Δposition for <paramref name="weights"/>.</summary>
    public Vector3 Displacement(int vertex, ReadOnlySpan<float> weights)
    {
        int first = (int)Ranges[vertex * 2], n = (int)Ranges[vertex * 2 + 1];
        var d = Vector3.Zero;
        for (int k = 0; k < n; k++)
        {
            int o = (first + k) * 8, m = (int)Entries[o + 3];
            float w = m < weights.Length ? weights[m] : 0;
            d += new Vector3(Entries[o], Entries[o + 1], Entries[o + 2]) * w;
        }
        return d;
    }

    /// <summary>Collects deltas in any order; <see cref="Build"/> groups them per vertex (stable: per vertex in insertion order).</summary>
    public sealed class Builder
    {
        private readonly int _nv, _nm;
        private readonly List<(int V, int M, Vector3 Dp, Vector3 Dn)> _e = new();
        public Builder(int vertexCount, int morphCount)
        {
            _nv = vertexCount;
            _nm = morphCount;
        }
        public void Add(int vertex, int morph, Vector3 dPos, Vector3 dNormal)
        {
            if ((uint)vertex >= (uint)_nv)
                throw new ArgumentOutOfRangeException(nameof(vertex));
            if ((uint)morph >= (uint)_nm)
                throw new ArgumentOutOfRangeException(nameof(morph));
            _e.Add((vertex, morph, dPos, dNormal));
        }
        public SparseMorphs Build()
        {
            var count = new int[_nv];
            foreach (var e in _e)
                count[e.V]++;
            var first = new int[_nv];
            for (int v = 1; v < _nv; v++)
                first[v] = first[v - 1] + count[v - 1];
            var fill = new int[_nv];
            var entries = new float[_e.Count * 8];
            foreach (var e in _e)
            {
                int o = (first[e.V] + fill[e.V]++) * 8;
                entries[o] = e.Dp.X;
                entries[o + 1] = e.Dp.Y;
                entries[o + 2] = e.Dp.Z;
                entries[o + 3] = e.M;
                entries[o + 4] = e.Dn.X;
                entries[o + 5] = e.Dn.Y;
                entries[o + 6] = e.Dn.Z;
            }
            var ranges = new float[_nv * 2];
            for (int v = 0; v < _nv; v++)
            {
                ranges[v * 2] = count[v] > 0 ? first[v] : 0;
                ranges[v * 2 + 1] = count[v];
            }
            return new SparseMorphs(_nv, _nm, ranges, entries);
        }
    }
}

// [wyrdmark-assets] Morph targets (glTF mesh.targets + mesh.weights + the "weights" animation path; three.js
// geometry.morphAttributes + mesh.morphTargetInfluences). A MorphTargets component blends its node's meshes on the CPU when
// its weights change (a bow's draw tension, a face's expression): per-instance vertex data, nothing per frame while the
// weights hold still. Many morphs over big meshes (a speaking head) want SparseMorphs (GPU, surface hook). Doc:
// docs/native/assets.md §3.
using System.Numerics;

namespace BdvEngine;

/// <summary>[wyrdmark-assets] The morph targets of one mesh: per target, per vertex Δposition (and Δnormal when the file has
/// them). <see cref="Absolute"/> holds exact absolute target positions when the source carried them (three.js
/// <c>morphTargetsRelative = false</c>; WYRDMARK's exporter writes them in <c>extras.absTargets</c>): the blend then is
/// three's, <c>base · (1 − Σw) + Σ w·target</c>, bit for bit the same arithmetic.</summary>
public sealed class MeshMorphs
{
    public int Count => Positions.Length;
    public int VertexCount
    {
        get;
    }
    /// <summary>Target names (glTF <c>mesh.extras.targetNames</c>), or "target0"….</summary>
    public string[] Names
    {
        get;
    }
    /// <summary>The weights a fresh instance starts with (glTF <c>mesh.weights</c>, else zeros).</summary>
    public float[] DefaultWeights
    {
        get;
    }
    /// <summary>Per target: 3 floats of Δposition per vertex.</summary>
    public float[][] Positions
    {
        get;
    }
    /// <summary>Per target: 3 floats of Δnormal per vertex, or null.</summary>
    public float[]?[] Normals
    {
        get;
    }
    /// <summary>Per target: the exact absolute positions, or null (then <see cref="Positions"/> deltas are used).</summary>
    public float[]?[] Absolute
    {
        get;
    }

    public MeshMorphs(int vertexCount, string[] names, float[] defaultWeights, float[][] positions, float[]?[] normals, float[]?[] absolute)
    {
        VertexCount = vertexCount;
        Names = names;
        DefaultWeights = defaultWeights;
        Positions = positions;
        Normals = normals;
        Absolute = absolute;
    }

    /// <summary>Index of the target called <paramref name="name"/>, or −1.</summary>
    public int IndexOf(string name) => Array.IndexOf(Names, name);

    /// <summary>Write <paramref name="baseVerts"/> morphed by <paramref name="weights"/> into <paramref name="dst"/> (same interleaved
    /// layout: position at 0, normal at 3 of each <paramref name="stride"/>-float vertex). Allocation-free.</summary>
    public void Blend(ReadOnlySpan<float> baseVerts, Span<float> dst, int stride, ReadOnlySpan<float> weights)
    {
        baseVerts.CopyTo(dst);
        int n = VertexCount, t = Math.Min(Count, weights.Length);
        bool abs = t > 0;
        float sum = 0f;
        for (int k = 0; k < t; k++)
        {
            sum += weights[k];
            if (Absolute[k] == null)
                abs = false;
        }
        if (abs)
        {
            // three.js morphTargetsRelative = false: transformed = base * (1 - Σw) + Σ w_k * target_k
            float baseInf = 1f - sum;
            for (int i = 0; i < n; i++)
            {
                int o = i * stride;
                float x = baseVerts[o] * baseInf, y = baseVerts[o + 1] * baseInf, z = baseVerts[o + 2] * baseInf;
                for (int k = 0; k < t; k++)
                {
                    float w = weights[k];
                    if (w == 0f)
                        continue;
                    var a = Absolute[k]!;
                    x += a[i * 3] * w;
                    y += a[i * 3 + 1] * w;
                    z += a[i * 3 + 2] * w;
                }
                dst[o] = x;
                dst[o + 1] = y;
                dst[o + 2] = z;
            }
        }
        else
            for (int k = 0; k < t; k++)
            {
                float w = weights[k];
                if (w == 0f)
                    continue;
                var d = Positions[k];
                for (int i = 0; i < n; i++)
                {
                    int o = i * stride;
                    dst[o] += d[i * 3] * w;
                    dst[o + 1] += d[i * 3 + 1] * w;
                    dst[o + 2] += d[i * 3 + 2] * w;
                }
            }
        bool anyNormals = false;
        for (int k = 0; k < t; k++)
        if (Normals[k] != null && weights[k] != 0f)
            anyNormals = true;
        if (!anyNormals)
            return;
        for (int k = 0; k < t; k++)
        {
            float w = weights[k];
            var d = Normals[k];
            if (w == 0f || d == null)
                continue;
            for (int i = 0; i < n; i++)
            {
                int o = i * stride + 3;
                dst[o] += d[i * 3] * w;
                dst[o + 1] += d[i * 3 + 1] * w;
                dst[o + 2] += d[i * 3 + 2] * w;
            }
        }
        for (int i = 0; i < n; i++)
        {
            int o = i * stride + 3;
            var v = new Vector3(dst[o], dst[o + 1], dst[o + 2]);
            float l = v.Length();
            if (l > 1e-12f)
            {
                dst[o] = v.X / l;
                dst[o + 1] = v.Y / l;
                dst[o + 2] = v.Z / l;
            }
        }
    }
}

/// <summary>
/// [wyrdmark-assets] The morph weights of one node (glTF: the node's mesh weights; three.js <c>morphTargetInfluences</c>).
/// The GLB loader adds it to every node whose mesh has targets, with that node's own copy of the morphing meshes. Set
/// <see cref="Weights"/>[i] (or <see cref="Set(string, float)"/>) whenever you like; the meshes are re-blended once, at the next
/// update, only when a weight changed. Animation clips drive it through their <c>weights</c> channels.
/// <code>
/// var bow = pack.Instantiate("items", "bow_hunter", nextId);
/// var m = bow.FindComponent&lt;MorphTargets&gt;()!;  m.Weights[0] = drawTension;   // 0..1
/// </code>
/// </summary>
public sealed class MorphTargets : BaseComponent
{
    /// <summary>The weights (one per target); edit in place.</summary>
    public readonly float[] Weights;
    /// <summary>Target names of the first morphing mesh.</summary>
    public string[] Names => _morphs.Length > 0 ? _morphs[0].Names : Array.Empty<string>();
    private readonly Mesh[] _meshes;          // this node's own (per instance) meshes, drawn by its mesh components
    private readonly float[][] _base;         // their unmorphed vertices
    private readonly MeshMorphs[] _morphs;
    private float[]? _scratch;
    private readonly float[] _applied;
    private bool _never = true;
    /// <summary>Times the meshes were re-blended (stats / tests).</summary>
    public int Blends
    {
        get; private set;
    }

    public MorphTargets(IReadOnlyList<(Mesh Mesh, float[] BaseVertices, MeshMorphs Morphs)> parts, float[] weights) : base(new MorphData())
    {
        _meshes = new Mesh[parts.Count];
        _base = new float[parts.Count][];
        _morphs = new MeshMorphs[parts.Count];
        for (int i = 0; i < parts.Count; i++)
        {
            _meshes[i] = parts[i].Mesh;
            _base[i] = parts[i].BaseVertices;
            _morphs[i] = parts[i].Morphs;
        }
        Weights = weights;
        InitialWeights = (float[])weights.Clone();
        _applied = new float[weights.Length];
        MixAcc = new float[weights.Length];
        MixTmp = new float[weights.Length];
    }

    /// <summary>The weights it was made with (what an animation's partial weight fills from).</summary>
    public readonly float[] InitialWeights;
    // the Animator's per-frame accumulators (allocation-free mixing)
    internal readonly float[] MixAcc, MixTmp;
    internal float MixSum;
    internal int MixStamp;

    /// <summary>Set the weight of the target called <paramref name="name"/> (no-op when there is none).</summary>
    public void Set(string name, float weight)
    {
        int i = Array.IndexOf(Names, name);
        if (i >= 0)
            Weights[i] = weight;
    }

    public override void Update(double deltaTime) => Apply();

    /// <summary>Re-blend now if a weight changed since the last blend (the component does it every update; animators call it
    /// right after writing weights).</summary>
    public void Apply()
    {
        bool changed = _never;
        for (int i = 0; i < Weights.Length && !changed; i++)
            changed = Weights[i] != _applied[i];
        if (!changed)
            return;
        _never = false;
        Array.Copy(Weights, _applied, Weights.Length);
        for (int p = 0; p < _meshes.Length; p++)
        {
            var mesh = _meshes[p];
            var b = _base[p];
            if (mesh.IsDisposed)
                continue;
            if (_scratch == null || _scratch.Length < b.Length)
                _scratch = new float[b.Length];
            var dst = _scratch.AsSpan(0, b.Length);
            _morphs[p].Blend(b, dst, mesh.Stride, Weights);
            mesh.UpdateVertexData(dst);
        }
        Blends++;
    }

    private sealed class MorphData : IComponentData
    {
        public string Name { get; set; } = "morphTargets";
        public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }
}

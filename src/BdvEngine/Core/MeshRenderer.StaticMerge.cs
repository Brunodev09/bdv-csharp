using System.Numerics;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// [malleus-perf2] Automatic static merging by material (<see cref="WorldEnvironment.StaticMerge"/>, OPT-IN): plain
/// <see cref="MeshComponent"/>s that have not moved for <see cref="StaticMergeSettings.StaticFrames"/> frames and share a
/// material, shadow flags and vertex layout are merged — per world cell of <see cref="StaticMergeSettings.CellSize"/>
/// metres, so culling keeps a useful granularity — into one mesh in world space, drawn with one call (Unity's "static
/// batching"). A member that moves, changes mesh / material, hides or leaves takes its group apart at once (its members
/// draw one by one that frame); the group is merged again once its members have been still long enough.
/// <para><b>Picture:</b> visually identical, not bit-identical — the merged vertices are transformed on the CPU (float32,
/// <see cref="Vector3.Transform(Vector3, Matrix4x4)"/>), the one-by-one draws on the GPU (the same product in another
/// order of operations): positions and normals differ in the last bits, so depth ties and edges can move by a pixel.
/// That is why it is opt-in.</para>
/// <para><b>What merges:</b> indexed triangle meshes without skinning, instancing, custom vertex streams or a draw range,
/// not mirrored, with an opaque or cutout material that has no custom shader and no surface hook (hook code may read
/// local-space positions; <see cref="Material.StaticMergeable"/> = true allows a hooked material whose code is world-space
/// safe, false keeps any material out). Members' CPU copies are read back once when released, and released again.</para>
/// <c>BDV_STATICMERGE=0</c> turns it off everywhere (A/B), <c>=1</c> on for every world (A/B of games that don't opt in).
/// </summary>
internal sealed partial class MeshRenderer
{
    internal static readonly bool? StaticMergeEnv = Environment.GetEnvironmentVariable("BDV_STATICMERGE") switch { "0" => false, "1" => true, _ => null };
    /// <summary>[malleus-perf2] RenderAB's flip (null = as configured) and the configured value of the last render.</summary>
    internal static bool? StaticMergeAB;
    internal static bool StaticMergeCurrent;
    /// <summary>[stats] Groups built so far, merged groups drawn last frame, members they stood for (all renderers).</summary>
    internal static long StaticMergeBuilds;
    public static int StaticMergeDrawn
    {
        get; private set;
    }
    public static int StaticMergeMembersDrawn
    {
        get; private set;
    }

    private sealed class SmMember
    {
        public MeshComponent Comp = null!;
        public Matrix4x4 World;
        public Mesh Mesh = null!;
        public Material Mat = null!;
        public bool Cast, Recv, Flags;
        public uint Layers;
        public int Unchanged, LastSeen = -1;
        public SmGroup? Group;          // the built group it is part of
        public SmGroup? Candidate;      // the group its key points to this frame (static members only)
    }

    private readonly record struct SmKey(Material Mat, int Stride, bool Colors, bool Cast, bool Recv, bool Flags, uint Layers, int Cx, int Cz, int Attrs);

    /// <summary>The custom per-vertex streams' names and sizes (members of a group carry the same ones).</summary>
    private static int AttrSignature(Mesh mesh)
    {
        var ca = mesh.CustomAttributes;
        if (ca.Count == 0)
            return 0;
        var h = new HashCode();
        for (int i = 0; i < ca.Count; i++)
        {
            h.Add(ca[i].Name);
            h.Add(ca[i].ItemSize);
        }
        return h.ToHashCode() | 1;
    }

    private sealed class SmGroup
    {
        public SmKey Key;
        public readonly List<SmMember> Built = new();
        public Mesh? Merged;
        public bool Broken;              // a built member changed / left: the merged mesh no longer matches
        public int SeenFrame = -1, Present, Static;
    }

    private bool _sm;
    private StaticMergeSettings _smCfg = null!;
    private readonly Dictionary<MeshComponent, SmMember> _smMembers = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<SmKey, SmGroup> _smGroups = new();
    private readonly List<SmMember> _smPending = new();
    private readonly List<SmGroup> _smTouched = new();
    private readonly List<SmKey> _smDead = new();
    private Dictionary<(Mesh, Material), int> _smPairNow = new(), _smPairPrev = new();   // candidates per (mesh, material), this / last frame

    private void StaticMergeBegin(WorldEnvironment env)
    {
        _smCfg = env.StaticMerge;
        StaticMergeCurrent = StaticMergeEnv ?? env.StaticMerge.Enabled;
        _sm = (StaticMergeAB ?? StaticMergeCurrent) && SharedFrame == null && !env.Transparency.ThreeOrder && !_autoBatch && !_collectingOverlay;
        _smPending.Clear();
        _smTouched.Clear();
        if (!_sm && _smGroups.Count > 0 && StaticMergeAB == null)
            StaticMergeClear();   // (a RenderAB flip keeps the groups for the next frame)
    }

    /// <summary>Can this component's draw ever be merged? (Cheap checks first.)</summary>
    private static bool SmEligible(Mesh mesh, Material mat, in Matrix4x4 world)
    {
        if (mesh.IsSkinned || mesh.InstanceCount >= 0 || mesh.Primitive != PrimitiveType.Triangles || !mesh.Indexed)
            return false;
        if (mesh.DrawStart != 0 || mesh.DrawCount >= 0)
            return false;
        var ca = mesh.CustomAttributes;   // per-vertex streams of their own merge along (an atlas region, a seed …)
        if (ca.Count > 0 && mesh.ViewOf != null)
            return false;   // (an index view's streams index its source's vertices)
        for (int i = 0; i < ca.Count; i++)
        if (ca[i].Divisor != 0 || ca[i].Buffer != null || ca[i].CpuReleased)
            return false;
        if (mat.StaticMergeable == false)
            return false;
        if (mat.CustomShader != null)
            return false;
        if (mat.SurfaceHook != null && mat.StaticMergeable != true)
            return false;
        if (mat.IsTransparent || mat.TwoPassTransparent || mat.NeedsSceneColor || mat.RenderOrder != 0)
            return false;
        if (mat.Blend is not (BlendMode.Opaque or BlendMode.Cutout))
            return false;
        return world.GetDeterminant() > 0f;
    }

    /// <summary>The scene walk found a static-merge candidate: held back until <see cref="StaticMergeResolve"/> (true), or
    /// false when it can't merge (it then takes the normal lanes at once).</summary>
    private bool StaticMergeOffer(SimObject o, MeshComponent mc, in Matrix4x4 world, bool cast, bool recv, bool flags)
    {
        var mesh = mc.Mesh;
        var mat = mc.Material;
        // a (mesh, material) pair repeated often enough already draws as ONE instanced draw (automatic instancing / the GPU
        // scene): merging its copies per cell would only split that draw — leave such pairs to instancing
        var pair = (mesh, mat);
        _smPairNow.TryGetValue(pair, out int seen);
        _smPairNow[pair] = seen + 1;
        bool repeated = _smPairPrev.TryGetValue(pair, out int prev) && prev >= InstanceThreshold;
        if (repeated || !SmEligible(mesh, mat, world))
        {
            if (_smMembers.Remove(mc, out var gone) && gone.Group != null)
                gone.Group.Broken = true;
            return false;
        }
        if (!_smMembers.TryGetValue(mc, out var m))
        {
            m = new SmMember { Comp = mc };
            _smMembers[mc] = m;
        }
        bool same = m.LastSeen >= 0 && m.World == world && ReferenceEquals(m.Mesh, mesh) && ReferenceEquals(m.Mat, mat) && m.Cast == cast && m.Recv == recv
                    && m.Flags == flags && m.Layers == o.Layers && m.LastSeen == _frame - 1;
        if (same)
        {
            if (m.Unchanged < int.MaxValue)
                m.Unchanged++;
        }
        else
        {
            if (m.Group != null)
                m.Group.Broken = true;
            m.Unchanged = 0;
            m.World = world;
            m.Mesh = mesh;
            m.Mat = mat;
            m.Cast = cast;
            m.Recv = recv;
            m.Flags = flags;
            m.Layers = o.Layers;
        }
        m.LastSeen = _frame;
        m.Candidate = null;
        if (m.Unchanged >= _smCfg.StaticFrames)
        {
            var b = Frustum.TransformBounds(new Bounds(mesh.BoundsMin, mesh.BoundsMax), world);
            float cs = MathF.Max(1f, _smCfg.CellSize);
            var key = new SmKey(mat, mesh.Stride, mesh.HasColors, cast, recv, flags, o.Layers, (int)MathF.Floor(b.Center.X / cs), (int)MathF.Floor(b.Center.Z / cs), AttrSignature(mesh));
            if (!_smGroups.TryGetValue(key, out var g))
            {
                g = new SmGroup { Key = key };
                _smGroups[key] = g;
            }
            if (g.SeenFrame != _frame)
            {
                g.SeenFrame = _frame;
                g.Present = 0;
                g.Static = 0;
                _smTouched.Add(g);
            }
            g.Static++;
            if (m.Group != null && !ReferenceEquals(m.Group, g))
                m.Group.Broken = true;
            if (ReferenceEquals(m.Group, g))
                g.Present++;
            m.Candidate = g;
        }
        else if (m.Group != null)
            m.Group.Broken = true;
        _smPending.Add(m);
        return true;
    }

    /// <summary>After the walk: draw every intact merged group once and every other held-back member one by one; build the
    /// groups that became ready (a bounded amount of geometry per frame).</summary>
    private void StaticMergeResolve()
    {
        if (!_sm)
            return;
        (_smPairPrev, _smPairNow) = (_smPairNow, _smPairPrev);
        _smPairNow.Clear();
        int drawn = 0, members = 0;
        long budget = Math.Max(1, _smCfg.MaxBuildVerticesPerFrame);
        // groups whose built members did not all come back this frame are broken
        foreach (var g in _smTouched)
        {
            if (g.Merged != null && (g.Broken || g.Present != g.Built.Count))
                Unbuild(g);
            else if (g.Merged != null && g.Static - g.Present >= Math.Max(8, g.Built.Count / 4))
                Unbuild(g);   // many newcomers: merge again
            if (g.Merged == null && g.Static >= Math.Max(2, _smCfg.MinMembers) && budget > 0)
                budget -= Build(g);
        }
        foreach (var (_, g) in _smGroups)
            if (g.SeenFrame != _frame && g.Merged != null)
                Unbuild(g);   // no member came: take it apart
        foreach (var m in _smPending)
        {
            var g = m.Group;
            if (g != null && g.Merged != null && ReferenceEquals(g, m.Candidate))
                continue;   // drawn by its group
            EnqueueOne(m);
        }
        foreach (var g in _smTouched)
        {
            if (g.Merged == null)
                continue;
            var k = g.Key;
            if (k.Flags)
            {
                _queueFlags.Add((Matrix4x4.Identity, g.Merged, k.Mat, k.Cast, k.Recv));
                _queueFlagComps.Add(null);
            }
            else
            {
                _queue.Add((Matrix4x4.Identity, g.Merged, k.Mat));
                _queueComps.Add(null);
            }
            drawn++;
            members += g.Built.Count;
        }
        // forget groups and members nobody has seen for a while
        if ((_frame & 255) == 0)
        {
            _smDead.Clear();
            foreach (var (k, g) in _smGroups)
            if (_frame - g.SeenFrame > 600)
                _smDead.Add(k);
            foreach (var k in _smDead)
            {
                if (_smGroups.Remove(k, out var g) && g.Merged != null)
                    Unbuild(g);
            }
            List<MeshComponent>? gone = null;
            foreach (var (c, m) in _smMembers)
            if (_frame - m.LastSeen > 600)
                (gone ??= new()).Add(c);
            if (gone != null)
            foreach (var c in gone)
                _smMembers.Remove(c);
        }
        StaticMergeDrawn = drawn;
        StaticMergeMembersDrawn = members;
    }

    /// <summary>A held-back member drawn on its own: the lanes the scene walk would have given it.</summary>
    private void EnqueueOne(SmMember m)
    {
        if (!m.Flags)
        {
            if (_gsCollect && GpuCollect(m.Comp, m.World))
                return;
            _queue.Add((m.World, m.Mesh, m.Mat));
            _queueComps.Add(m.Comp);
        }
        else
        {
            _queueFlags.Add((m.World, m.Mesh, m.Mat, m.Cast, m.Recv));
            _queueFlagComps.Add(m.Comp);
        }
    }

    private void Unbuild(SmGroup g)
    {
        foreach (var m in g.Built)
        if (ReferenceEquals(m.Group, g))
            m.Group = null;
        g.Built.Clear();
        g.Merged?.Dispose();
        g.Merged = null;
        g.Broken = false;
    }

    /// <summary>Merge the group's static members of this frame (in scene-walk order) into one world-space mesh; returns the
    /// vertices written (the per-frame build budget).</summary>
    private long Build(SmGroup g)
    {
        var verts = new List<float>(1024);
        var idx = new List<uint>(1024);
        int stride = g.Key.Stride;
        List<(string name, int size, List<float> data)>? attrs = null;   // the members' custom per-vertex streams, merged alike
        int maxV = Math.Max(1024, _smCfg.MaxGroupVertices);
        var remap = new Dictionary<uint, uint>();
        foreach (var m in _smPending)
        {
            if (!ReferenceEquals(m.Candidate, g))
                continue;
            var mesh = m.Mesh;
            bool released = mesh.CpuReleased;
            var src = mesh.VertexData;          // (a released copy is read back once)
            int n = mesh.IndexCount;
            if (verts.Count / stride + n > maxV)
                continue;   // full: this member keeps drawing on its own
            var world = m.World;
            var nrm = Matrix4x4.Invert(world, out var inv) ? Matrix4x4.Transpose(inv) : world;
            remap.Clear();
            var ca = mesh.CustomAttributes;
            if (attrs == null && ca.Count > 0)
            {
                attrs = new();
                foreach (var a in ca)
                    attrs.Add((a.Name, a.ItemSize, new List<float>()));
            }
            var i16 = mesh.Indices16;
            var i32 = mesh.Indices32;
            for (int i = 0; i < n; i++)
            {
                uint vi = i16.Length > 0 ? i16[i] : i32[i];
                if (!remap.TryGetValue(vi, out uint ni))
                {
                    ni = (uint)(verts.Count / stride);
                    remap[vi] = ni;
                    int o = (int)vi * stride;
                    var p = Vector3.Transform(new Vector3(src[o], src[o + 1], src[o + 2]), world);
                    var nn = Vector3.TransformNormal(new Vector3(src[o + 3], src[o + 4], src[o + 5]), nrm);
                    verts.Add(p.X);
                    verts.Add(p.Y);
                    verts.Add(p.Z);
                    verts.Add(nn.X);
                    verts.Add(nn.Y);
                    verts.Add(nn.Z);
                    for (int k = 6; k < stride; k++)
                        verts.Add(src[o + k]);   // uv, colour as they are
                    if (attrs != null)
                        for (int q = 0; q < attrs.Count; q++)
                        {
                            var d = ca[q].Data;
                            int sz = attrs[q].size;
                            for (int k = 0; k < sz; k++)
                                attrs[q].data.Add(d[(int)vi * sz + k]);
                        }
                }
                idx.Add(ni);
            }
            if (released)
                (mesh.ViewOf ?? mesh).ReleaseCpu();
            g.Built.Add(m);
            m.Group = g;
        }
        if (g.Built.Count < Math.Max(2, _smCfg.MinMembers))
        {
            foreach (var m in g.Built)
                m.Group = null;
            g.Built.Clear();
            return verts.Count / stride;
        }
        int vc = verts.Count / stride;
        var va = verts.ToArray();
        g.Merged = vc <= 65535 ? new Mesh(va, idx.Select(x => (ushort)x).ToArray(), colors: g.Key.Colors) : new Mesh(va, idx.ToArray(), colors: g.Key.Colors);
        if (attrs != null)
        foreach (var (name, size, data) in attrs)
            g.Merged.SetAttribute(name, data.ToArray(), size);
        g.Merged.CpuCopy = MeshCpuCopy.Release;
        g.Broken = false;
        g.Present = g.Built.Count;
        StaticMergeBuilds++;
        return vc;
    }

    private void StaticMergeClear()
    {
        foreach (var (_, g) in _smGroups)
        if (g.Merged != null)
            Unbuild(g);
        _smGroups.Clear();
        _smMembers.Clear();
    }

    private void DisposeStaticMerge() => StaticMergeClear();
}

/// <summary>[malleus-perf2] Automatic static merging by material (<see cref="WorldEnvironment.StaticMerge"/>; OPT-IN, see
/// MeshRenderer.StaticMerge.cs and docs/native/perf.md §9).</summary>
public sealed class StaticMergeSettings
{
    /// <summary>Merge still, plain meshes that share a material into one draw per world cell. Off by default (the merged
    /// picture is visually identical, not bit-identical). <c>BDV_STATICMERGE=0|1</c> overrides it.</summary>
    public bool Enabled;
    /// <summary>World size of a merge cell (metres, XZ): smaller keeps finer culling, larger merges more.</summary>
    public float CellSize = 64f;
    /// <summary>Fewest members a group needs to be merged.</summary>
    public int MinMembers = 2;
    /// <summary>Frames a member's transform, mesh, material and flags must stay the same before it joins a group.</summary>
    public int StaticFrames = 30;
    /// <summary>Most vertices one merged mesh holds (the rest of the cell's members draw one by one).</summary>
    public int MaxGroupVertices = 1 << 20;
    /// <summary>Most vertices merged per frame (spreads the cost of a big scene's first merge over frames).</summary>
    public int MaxBuildVerticesPerFrame = 200_000;
}

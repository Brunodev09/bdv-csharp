// [wyrdmark-cloth] Cloth on a node: a ClothSim (BdvEngine.Core) bound to the scene — anchors pinned to joints, collider
// proxies on joints, a dynamic render mesh drawn by a MeshComponent on the same node — stepped by ClothSystem on the job
// workers (or the GPU batch, ClothGpu) with distance LOD, an off-screen freeze and sleeping.
using System.Numerics;
using BdvEngine.Physics3D;

namespace BdvEngine;

/// <summary>[wyrdmark-cloth] A collider proxy carried by a joint (or any node): its shape in the node's local space.</summary>
public struct ClothColliderBinding
{
    public SimObject Node;
    public ClothColliderKind Kind;
    /// <summary>Local ends (capsule), centre (sphere, box), a point (plane).</summary>
    public Vector3 A, B;
    public float RadiusA, RadiusB;
    public Quaternion Rotation;
    public Vector3 HalfExtents;
    /// <summary>Plane: the normal in WORLD space (a ground stays horizontal whatever the root's tilt); <see cref="A"/> is local.</summary>
    public Vector3 Normal;
}

/// <summary>
/// [wyrdmark-cloth] A simulated cloth drawn on its node (docs/native/cloth.md). The node gets a <see cref="MeshComponent"/>
/// with the cloth's dynamic mesh (its material, shadows, culling, every render path as any mesh); vertices are written in
/// the node's local space each frame. Put the node under the wearer (it hides, culls and streams with it) or anywhere.
/// <code>
/// var asset = ClothAsset.Grid("cape", 7, 10, (u, v) => layout(u, v));                       // shared by every wearer
/// var cape = new ClothComponent(asset, material, new ClothParams { Weight = 1.1f });
/// cape.Anchors[0] = anim.Joint("chest");                       // pins follow the chest
/// cape.BindRest(heroRoot);                                     // rest pose → anchor space (the skin's bind pose)
/// cape.AddCapsuleRest(anim.Joint("spine")!, new(0, 1.04f, 0), new(0, 1.24f, 0), 0.145f);   // body proxies (rest space)
/// cape.AddGround(anim.Joint("root")!, 0.03f);
/// var node = new SimObject(w.NextId(), "cape"); node.AddComponent(cape); heroRoot.AddChild(node);
/// </code>
/// ClothSystem steps every loaded cloth once per frame (after the game's update, before rendering), so a cloth needs no
/// code per frame. Read <see cref="Stats"/> (aero force: a sail's pull) after it.
/// </summary>
public sealed class ClothComponent : BaseComponent
{
    public readonly ClothAsset Asset;
    public readonly ClothSim Sim;
    /// <summary>The cloth's behaviour (plain fields; shared objects are fine).</summary>
    public ClothParams Params
    {
        get => Sim.Params; set => Sim.Params = value;
    }
    /// <summary>The wind it feels (default <see cref="WindField.Default"/>; null = still air).</summary>
    public WindField? Wind
    {
        get => Sim.Wind; set => Sim.Wind = value;
    }
    /// <summary>Per anchor slot: the node whose world matrix carries the pinned particles (a joint, a yard, a pole).</summary>
    public readonly SimObject?[] Anchors;
    /// <summary>Per anchor slot: a vertex of a skinned mesh instead of a node (a cloak pinned to the collar of a skinned armour
    /// piece): its skinned position this frame, oriented by its most-weighted joint. Set with <see cref="AnchorToVertex"/>.</summary>
    public readonly (SkinnedMeshComponent Mesh, int Vertex)?[] VertexAnchors;
    /// <summary>Collider proxies (rebuilt in world space every frame from their nodes).</summary>
    public readonly List<ClothColliderBinding> Colliders = new();
    /// <summary>World-space colliders added as they are (a ship's deck, a wall), after the bound ones.</summary>
    public readonly List<ClothCollider> WorldColliders = new();

    // ── fitting the rest pose to the wearer ──
    /// <summary>Scale of anchor-local rest offsets (pins, rest-space colliders): fits a garment authored on one body to
    /// another (WYRDMARK: (shoulder span / 0.22, spine length / 0.54, 1)). Applied by <see cref="BindRest"/>.</summary>
    public Vector3 FitScale = Vector3.One;
    /// <summary>Multiplies the radii of colliders added in rest space.</summary>
    public float FitRadiusScale = 1f;

    // ── LOD ──
    /// <summary>Distances (m) from the camera: full rate inside <see cref="NearDistance"/>; half the substeps to
    /// <see cref="MidDistance"/>; every other frame (double step) to <see cref="FarDistance"/>; frozen beyond.</summary>
    public float NearDistance = 22f, MidDistance = 50f, FarDistance = 110f;
    /// <summary>Simulate a half-resolution version of the cloth (grids: <see cref="ClothAsset.Coarse"/>) from
    /// <see cref="MidDistance"/> on; the full render mesh is interpolated from it.</summary>
    public bool CoarseLod = true;
    /// <summary>The coarse version runs now.</summary>
    public bool OnCoarse => _onCoarse;
    private ClothSim? _coarse; private bool _onCoarse;
    private ClothSim Active => _onCoarse ? _coarse! : Sim;
    /// <summary>Freeze (carry rigidly) while outside the camera's view.</summary>
    public bool FreezeOffscreen = true;
    /// <summary>False = not simulated (keeps its last pose, carried by its anchor).</summary>
    public bool Simulate = true;
    /// <summary>LOD chosen this frame: 0 full, 1 fewer substeps, 2 every other frame, 3 frozen (far / off-screen / hidden).</summary>
    public int Lod
    {
        get; internal set;
    }
    /// <summary>Run on the GPU batch (<see cref="ClothGpu"/>) when compute exists: Auto = when many cloths are loaded (see
    /// <see cref="ClothGpu.MinCloths"/>) and the game does not read this cloth's <see cref="Stats"/>.</summary>
    public ClothDevice Device = ClothDevice.Auto;
    /// <summary>The game reads <see cref="Stats"/> (a sail's pull, a gate's penetration): Auto keeps it on the CPU.</summary>
    public bool NeedsStats;
    /// <summary>The last step's numbers (of the coarse version while it runs).</summary>
    public ClothStepStats Stats => Active.Stats;

    /// <summary>The render mesh (dynamic: rewritten each simulated frame) and the component that draws it.</summary>
    public Mesh Mesh
    {
        get;
    }
    public MeshComponent MeshComponent
    {
        get;
    }
    private readonly float[] _verts;
    private readonly int _stride;
    internal bool _dirty;
    internal int _frame;
    internal float _dtAcc;
    internal Vector3 _lastWorldMin, _lastWorldMax;
    internal bool _gpu;   // simulated by ClothGpu this frame (set by the system)
    internal int _gpuSlot = -1;
    private ClothCollider[] _colScratch = new ClothCollider[16];
    private bool _registered;

    /// <param name="material">How it draws (double-sided cloth: <c>material.DoubleSided = true</c>).</param>
    /// <param name="template">A render mesh to deform (an exported garment: its uv, colours and custom attributes are kept;
    /// it must have the asset's render vertices in the same order); null = built from the asset.</param>
    public ClothComponent(ClothAsset asset, Material material, ClothParams? p = null, Mesh? template = null)
        : base(new ClothData())
    {
        Asset = asset;
        Sim = new ClothSim(asset, p, WindField.Default);
        Anchors = new SimObject?[Math.Max(1, asset.AnchorSlots)];
        VertexAnchors = new (SkinnedMeshComponent, int)?[Anchors.Length];
        Mesh = template != null ? CopyMesh(template, asset) : BuildMesh(asset);
        Mesh.CpuCopy = MeshCpuCopy.Keep;
        _stride = Mesh.Stride;
        _verts = Mesh.VertexData.ToArray();
        MeshComponent = new MeshComponent(Mesh, material);
    }

    /// <summary>A render mesh for the asset: rest positions, normals, uv = grid (u, v) for grids, else (0, 0).</summary>
    public static Mesh BuildMesh(ClothAsset a, ReadOnlySpan<Vector2> uvs = default)
    {
        int rv = a.RenderVertexCount;
        var v = new float[rv * Mesh.FloatsPerVertex];
        for (int i = 0; i < rv; i++)
        {
            int p = a.RenderMap == null ? i : a.RenderMap[i];
            var pos = a.Rest[p];
            int o = i * Mesh.FloatsPerVertex;
            v[o] = pos.X;
            v[o + 1] = pos.Y;
            v[o + 2] = pos.Z;
            v[o + 4] = 1;
            Vector2 uv = !uvs.IsEmpty ? uvs[i] : a.GridCols > 0 ? new Vector2((p % a.GridCols) / (float)(a.GridCols - 1), (p / a.GridCols) / (float)(a.GridRows - 1)) : default;
            v[o + 6] = uv.X;
            v[o + 7] = uv.Y;
        }
        var idx = new uint[a.Tris.Length];
        // render indices: the asset's triangles are over particles; with a render map, use the first render vertex of each
        if (a.RenderMap == null)
        for (int i = 0; i < idx.Length; i++)
            idx[i] = (uint)a.Tris[i];
        else
        {
            var first = new int[a.ParticleCount];
            Array.Fill(first, -1);
            for (int i = 0; i < a.RenderMap.Length; i++)
            if (first[a.RenderMap[i]] < 0)
                first[a.RenderMap[i]] = i;
            for (int i = 0; i < idx.Length; i++)
                idx[i] = (uint)first[a.Tris[i]];
        }
        return new Mesh(v, idx);
    }

    private static Mesh CopyMesh(Mesh t, ClothAsset a)
    {
        if (t.VertexCount != a.RenderVertexCount)
            throw new ArgumentException($"ClothComponent: the template mesh has {t.VertexCount} vertices, the cloth '{a.Name}' renders {a.RenderVertexCount}.");
        if (t.IsSkinned)
            throw new ArgumentException("ClothComponent: the template must be a static mesh (the cloth replaces the skinning).");
        var v = t.VertexData.ToArray();
        Mesh m;
        if (!t.Indices32.IsEmpty)
            m = new Mesh(v, t.Indices32.ToArray(), false, t.HasColors);
        else if (!t.Indices16.IsEmpty)
            m = new Mesh(v, t.Indices16.ToArray(), false, t.HasColors);
        else
            m = new Mesh(v, (ushort[]?)null, false, t.HasColors);
        foreach (var at in t.CustomAttributes)
        if (!at.PerInstance && at.Buffer == null)
            m.SetAttribute(at.Name, (float[])at.Data.Clone(), at.ItemSize);
        m.Source = t.Source;
        return m;
    }

    // ── binding ──
    /// <summary>Rest pose → each anchor's local space, from <paramref name="skeletonRoot"/>: the inverse bind matrix of the
    /// anchor joint in a <see cref="Skin"/> under it when there is one (the asset is in the skin's model space), else the
    /// anchor's current transform relative to the root (call it while the rig is at rest). Applies <see cref="FitScale"/>.
    /// Without a root: the anchors' current world matrices (a banner placed at rest).</summary>
    public ClothComponent BindRest(SimObject? skeletonRoot = null)
    {
        for (int s = 0; s < Anchors.Length; s++)
        {
            var a = Anchors[s];
            if (a == null)
                continue;
            Sim.AnchorRestInverse[s] = RestInverse(a, skeletonRoot);
        }
        Sim.RecomputePins();
        if (FitScale != Vector3.One)
        for (int i = 0; i < Asset.ParticleCount; i++)
            Sim.SetPinLocal(i, Sim.PinLocal[i] * FitScale);
        return this;
    }

    /// <summary>Pin anchor slot <paramref name="slot"/> to vertex <paramref name="vertex"/> of a skinned mesh (attachment
    /// vertices): pins follow that vertex as the skin deforms. The cloth's rest pose is in the mesh's model (bind) space;
    /// the slot's rest inverse is set from the vertex's bind position and its main joint's bind orientation.</summary>
    public ClothComponent AnchorToVertex(int slot, SkinnedMeshComponent mesh, int vertex)
    {
        VertexAnchors[slot] = (mesh, vertex);
        Anchors[slot] = mesh.Owner;
        var (pos, joint, _) = VertexBind(mesh, vertex);
        Matrix4x4.Invert(mesh.Skin.InverseBind[joint], out var bind);
        var restWorld = bind;
        restWorld.M41 = pos.X;
        restWorld.M42 = pos.Y;
        restWorld.M43 = pos.Z;
        Sim.AnchorRestInverse[slot] = Inv(restWorld);
        Sim.RecomputePins();
        return this;
    }
    private static (Vector3 Pos, int MainJoint, int Stride) VertexBind(SkinnedMeshComponent mesh, int v)
    {
        var d = mesh.Mesh.VertexData;
        int st = mesh.Mesh.Stride, o = v * st;
        int best = 0;
        float bw = -1;
        for (int k = 0; k < 4; k++)
        if (d[o + 12 + k] > bw)
        {
            bw = d[o + 12 + k];
            best = (int)d[o + 8 + k];
        }
        return (new Vector3(d[o], d[o + 1], d[o + 2]), best, st);
    }
    /// <summary>The skinned world matrix of a vertex anchor this frame (linear-blend position, main joint's rotation).</summary>
    private static Matrix4x4 VertexWorld(SkinnedMeshComponent mesh, int v)
    {
        var d = mesh.Mesh.VertexData;
        int st = mesh.Mesh.Stride, o = v * st;
        var p0 = new Vector3(d[o], d[o + 1], d[o + 2]);
        var skin = mesh.Skin;
        Vector3 p = Vector3.Zero;
        float wsum = 0;
        int best = 0;
        float bw = -1;
        for (int k = 0; k < 4; k++)
        {
            float wk = d[o + 12 + k];
            if (wk <= 0)
                continue;
            int j = (int)d[o + 8 + k];
            var jm = skin.InverseBind[j] * ClothSystem.FreshWorldCached(skin.Joints[j]);
            p += Vector3.Transform(p0, jm) * wk;
            wsum += wk;
            if (wk > bw)
            {
                bw = wk;
                best = j;
            }
        }
        if (wsum <= 0)
            return ClothSystem.FreshWorldCached(mesh.Owner);
        p /= wsum;
        var m = skin.InverseBind[best] * ClothSystem.FreshWorldCached(skin.Joints[best]);
        Matrix4x4.Invert(skin.InverseBind[best], out var bind);
        var r = bind * m;   // the joint's bind frame carried to now
        r.M41 = p.X;
        r.M42 = p.Y;
        r.M43 = p.Z;
        return r;
    }

    /// <summary>Model (rest) space → <paramref name="joint"/>'s local space (the inverse of its rest world matrix relative to
    /// <paramref name="root"/>; a skin's inverse bind when the joint is skinned).</summary>
    public static Matrix4x4 RestInverse(SimObject joint, SimObject? root)
    {
        if (root != null)
        {
            var skin = FindSkin(root, joint, out int ji);
            if (skin != null)
                return skin.InverseBind[ji];
            var rel = ClothSystem.FreshWorld(joint) * Inv(ClothSystem.FreshWorld(root));
            return Inv(rel);
        }
        return Inv(ClothSystem.FreshWorld(joint));
    }

    private static Skin? FindSkin(SimObject root, SimObject joint, out int index)
    {
        index = -1;
        var stack = new Stack<SimObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            foreach (var c in n.Components)
                if (c is SkinnedMeshComponent sm)
                {
                    int k = Array.IndexOf(sm.Skin.Joints, joint);
                    if (k >= 0)
                    {
                        index = k;
                        return sm.Skin;
                    }
                }
            foreach (var ch in n.Children)
                stack.Push(ch);
        }
        return null;
    }
    private static Matrix4x4 Inv(in Matrix4x4 m)
    {
        Matrix4x4.Invert(m, out var r);
        return r;
    }

    /// <summary>A capsule on <paramref name="node"/> in its local space.</summary>
    public ClothComponent AddCapsule(SimObject node, Vector3 a, Vector3 b, float radiusA, float radiusB = -1)
    {
        Colliders.Add(new ClothColliderBinding { Node = node, Kind = ClothColliderKind.Capsule, A = a, B = b, RadiusA = radiusA, RadiusB = radiusB < 0 ? radiusA : radiusB, Rotation = Quaternion.Identity });
        return this;
    }
    /// <summary>A capsule given in the REST (model) space of the skeleton under <paramref name="root"/> (WYRDMARK's body
    /// capsules), moved into <paramref name="joint"/>'s space by its rest inverse, scaled by <see cref="FitScale"/> /
    /// <see cref="FitRadiusScale"/>.</summary>
    public ClothComponent AddCapsuleRest(SimObject joint, SimObject root, Vector3 a, Vector3 b, float radiusA, float radiusB = -1)
    {
        var inv = RestInverse(joint, root);
        return AddCapsule(joint, Vector3.Transform(a, inv) * FitScale, Vector3.Transform(b, inv) * FitScale, radiusA * FitRadiusScale, (radiusB < 0 ? radiusA : radiusB) * FitRadiusScale);
    }
    public ClothComponent AddSphere(SimObject node, Vector3 centre, float radius)
    {
        Colliders.Add(new ClothColliderBinding { Node = node, Kind = ClothColliderKind.Sphere, A = centre, B = centre, RadiusA = radius, RadiusB = radius, Rotation = Quaternion.Identity });
        return this;
    }
    public ClothComponent AddBox(SimObject node, Vector3 centre, Quaternion rotation, Vector3 halfExtents)
    {
        Colliders.Add(new ClothColliderBinding { Node = node, Kind = ClothColliderKind.Box, A = centre, B = centre, Rotation = rotation, HalfExtents = halfExtents });
        return this;
    }
    /// <summary>A horizontal ground under the wearer: the plane y = (node's world y) + <paramref name="offset"/>
    /// (WYRDMARK: the root bone + 3 cm).</summary>
    public ClothComponent AddGround(SimObject node, float offset = 0.03f)
    {
        Colliders.Add(new ClothColliderBinding { Node = node, Kind = ClothColliderKind.Plane, A = new Vector3(0, 0, 0), B = new Vector3(0, offset, 0), Normal = Vector3.UnitY, Rotation = Quaternion.Identity });
        return this;
    }
    /// <summary>Body proxies from the Physics3D colliders under <paramref name="root"/> (<see cref="SphereCollider3D"/>,
    /// <see cref="CapsuleCollider3D"/> (along local y), <see cref="BoxCollider3D"/>): each rides its node.</summary>
    public ClothComponent AddPhysicsColliders(SimObject root, float inflate = 0f)
    {
        var stack = new Stack<SimObject>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            foreach (var c in n.Components)
            {
                if (c is not Collider3D col)
                    continue;
                var rot = Quaternion.CreateFromYawPitchRoll(col.RotationDegrees.Y * MathF.PI / 180, col.RotationDegrees.X * MathF.PI / 180, col.RotationDegrees.Z * MathF.PI / 180);
                switch (col)
                {
                    case SphereCollider3D s:
                        AddSphere(n, col.Center, s.Radius + inflate);
                        break;
                    case CapsuleCollider3D cap:
                        {
                            float half = MathF.Max(0, cap.Height * 0.5f - cap.Radius);
                            var ax = Vector3.Transform(new Vector3(0, half, 0), rot);
                            AddCapsule(n, col.Center - ax, col.Center + ax, cap.Radius + inflate);
                            break;
                        }
                    case BoxCollider3D b:
                        AddBox(n, col.Center, rot, b.Size * 0.5f + new Vector3(inflate));
                        break;
                }
            }
            foreach (var ch in n.Children)
                stack.Push(ch);
        }
        return this;
    }

    /// <summary>Forget the motion (teleport, respawn, re-equip): re-placed at rest around its anchors on the next step.</summary>
    public void ResetSim() => _resetPending = true;
    internal bool _resetPending;

    // ── per frame (ClothSystem) ──
    /// <summary>Main thread: anchors, colliders (fresh world matrices from the local transforms: the animator's pose of this
    /// frame, whatever order the scene updated in).</summary>
    internal void Gather()
    {
        // resolution LOD: hand over between the full cloth and its coarse version (main thread, before the inputs)
        bool coarse = CoarseLod && Lod >= 2 && !_gpu && Asset.Coarse != null && Sim.IsPlaced && !_resetPending;
        if (coarse && !_onCoarse)
        {
            _coarse ??= new ClothSim(Asset.Coarse!, Sim.Params, Sim.Wind);
            _coarse.TakeCoarseFrom(Sim);
            _onCoarse = true;
        }
        else if (!coarse && _onCoarse)
        {
            Sim.InterpolateFrom(_coarse!, takeFrame: true);
            _onCoarse = false;
        }
        var sim = Active;
        for (int s = 0; s < Anchors.Length; s++)
        {
            if (VertexAnchors[s] is { } va)
            {
                sim.SetAnchor(s, VertexWorld(va.Mesh, va.Vertex));
                continue;
            }
            var a = Anchors[s] ?? Owner;
            sim.SetAnchor(s, ClothSystem.FreshWorldCached(a));
        }
        int n = Colliders.Count + WorldColliders.Count;
        if (_colScratch.Length < n)
            _colScratch = new ClothCollider[Math.Max(n, _colScratch.Length * 2)];
        for (int i = 0; i < Colliders.Count; i++)
        {
            var b = Colliders[i];
            var m = ClothSystem.FreshWorldCached(b.Node);
            ref var c = ref _colScratch[i];
            c.Kind = b.Kind;
            c.RadiusA = b.RadiusA;
            c.RadiusB = b.RadiusB;
            c.HalfExtents = b.HalfExtents;
            switch (b.Kind)
            {
                case ClothColliderKind.Plane:
                    c.A = Vector3.Transform(b.A, m) + b.B;
                    c.B = c.A;
                    c.Normal = b.Normal;
                    c.Rotation = Quaternion.Identity;
                    break;
                case ClothColliderKind.Box:
                    {
                        c.A = Vector3.Transform(b.A, m);
                        c.B = c.A;
                        Matrix4x4.Decompose(m, out _, out var r, out _);
                        c.Rotation = Quaternion.Normalize(b.Rotation * r);
                        break;
                    }
                default:
                    {
                        c.A = Vector3.Transform(b.A, m);
                        c.B = Vector3.Transform(b.B, m);
                        // radii scale with the node's (uniform) scale
                        float sc = new Vector3(m.M11, m.M12, m.M13).Length();
                        if (MathF.Abs(sc - 1) > 1e-4f)
                        {
                            c.RadiusA *= sc;
                            c.RadiusB *= sc;
                        }
                        c.Rotation = Quaternion.Identity;
                        break;
                    }
            }
        }
        for (int i = 0; i < WorldColliders.Count; i++)
            _colScratch[Colliders.Count + i] = WorldColliders[i];
        sim.SetColliders(_colScratch.AsSpan(0, n));
        if (_resetPending)
        {
            _resetPending = false;
            sim.Reset();
        }
    }

    /// <summary>Worker thread: step (with this frame's LOD) and write the render vertices.</summary>
    internal void StepAndWrite(float dt, in Matrix4x4 nodeWorldInv)
    {
        var sim = Active;
        switch (Lod)
        {
            case 3:
                if (!sim.IsFrozen)
                    sim.Freeze();
                sim.CarryFrozen();
                break;
            case 2:
                if (sim.IsFrozen)
                    sim.Unfreeze();
                _dtAcc += dt;
                if ((_frame & 1) == 0)
                {
                    sim.Step(_dtAcc);
                    _dtAcc = 0;
                }
                else
                    sim.CarryWithAnchor();
                break;
            default:
                if (sim.IsFrozen)
                    sim.Unfreeze();
                _dtAcc = 0;
                sim.Step(dt, Lod == 1 ? 0.5f : 1f);
                break;
        }
        if (_onCoarse)
            Sim.InterpolateFrom(_coarse!, takeFrame: false);
        WriteVertices(nodeWorldInv);
    }

    internal void WriteVertices(in Matrix4x4 nodeWorldInv)
    {
        var toLocal = Matrix4x4.CreateTranslation(Sim.Origin) * nodeWorldInv;
        Sim.WriteVertices(_verts, _stride, 3, toLocal);
        var (mn, mx) = Sim.WorldBounds();
        _lastWorldMin = mn;
        _lastWorldMax = mx;
        _dirty = true;
    }

    /// <summary>Main thread: upload what <see cref="StepAndWrite"/> wrote.</summary>
    internal void Upload()
    {
        if (!_dirty)
            return;
        _dirty = false;
        Mesh.UpdateVertexData(_verts);
    }

    // ── lifecycle ──
    public override void SetOwner(SimObject owner)
    {
        base.SetOwner(owner);
        if (!owner.Components.Contains(MeshComponent))
            owner.AddComponent(MeshComponent);
    }
    public override void Load()
    {
        if (!_registered)
        {
            _registered = true;
            ClothSystem.Register(this);
        }
        if (Owner != null && !_gpu && !Owner.Components.Contains(MeshComponent))
            Owner.AddComponent(MeshComponent);   // (re-loaded after a GPU spell)
    }
    public override void Unload()
    {
        if (_registered)
        {
            _registered = false;
            ClothSystem.Unregister(this);
        }
    }

    private sealed class ClothData : IComponentData
    {
        public string Name { get; set; } = "cloth";
        public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }
}

/// <summary>[wyrdmark-cloth] Where a cloth simulates.</summary>
public enum ClothDevice
{
    Auto, Cpu, Gpu
}

using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace BdvEngine;

/// <summary>
/// One mesh + material drawn <see cref="Count"/> times in a single instanced draw call, each instance with its own
/// matrix and optional colour — three.js's <c>InstancedMesh</c> as an engine component. No SimObject per instance, so
/// 10 000 instances cost one draw and (when nothing changed) no per-frame CPU work.
///
/// <code>
/// var trees = new InstancedMeshComponent(mesh, material, capacity: 5000);
/// for (int i = 0; i &lt; 5000; i++) trees.SetMatrixAt(i, Matrix4x4.CreateTranslation(x, 0, z));
/// trees.SetColorAt(7, new Vector3(1, 0.4f, 0.2f));      // per-instance tint (multiplies v_color)
/// var phase = trees.SetInstanceAttribute("aPhase", 1);    // per-instance data for a hook / custom shader
/// phase.Data[7] = 0.25f; phase.MarkDirty();
/// node.AddComponent(trees);
/// </code>
///
/// <para>Matrices are local to the owner node (moving the node moves them all). After editing data through the arrays
/// directly call <see cref="MarkMatricesDirty"/> / <see cref="MarkColorsDirty"/>; the Set* helpers mark for you.
/// Shaders: built-in shading multiplies <c>v_color</c> by the instance colour; hooks read <c>i_color</c> in Vertex code and
/// any per-instance attribute declared in <see cref="SurfaceHook.Attributes"/>; <see cref="Materials.Shader"/> vertex
/// stages declare <c>in float aPhase;</c>. Casts shadows through the instanced depth pass; transparent materials draw as
/// one sorted entry after the other transparent geometry.</para>
/// </summary>
public sealed class InstancedMeshComponent : BaseComponent, IInstanceAttributeSource
{
    public Mesh Mesh
    {
        get; set;
    }
    /// <summary>The material drawn. The component holds a reference on it (<see cref="MaterialManager"/>) from
    /// construction to Unload; switching it moves the reference.</summary>
    public Material Material
    {
        get => _material;
        set
        {
            if (ReferenceEquals(value, _material))
                return;
            if (_holds)
            {
                MaterialManager.Acquire(value);
                MaterialManager.Release(_material);
            }
            _material = value;
        }
    }
    private Material _material;
    private bool _holds;   // see MeshComponent: taken at construction, given back by Unload (once), taken again by Load
    /// <summary>[three] Object sort key of <see cref="TransparencySettings.ThreeOrder"/> (three.js <c>object.id</c>); 0 by default.</summary>
    public int SortId
    {
        get; set;
    }
    /// <summary>Owner data for renderers layered on the engine (BdvEngine.Three: the three.js object drawn). Not used by the engine.</summary>
    public object? Tag
    {
        get; set;
    }
    public int Capacity => MatrixData.Length / 16;
    private int _count;
    /// <summary>Instances drawn (≤ <see cref="Capacity"/>).</summary>
    public int Count
    {
        get => _count; set => _count = Math.Clamp(value, 0, Capacity);
    }

    // [malleus-flora] separate shadow range (three.js swaps InstancedMesh.count in onBeforeRender / onBeforeShadow)
    /// <summary>Instances drawn into shadow maps: [0, ShadowCount) — null (default) = <see cref="Count"/>. 0 = this component
    /// casts nothing although its material does (three's <c>mesh.castShadow = false</c> on one of several meshes sharing a
    /// material); <see cref="Count"/> 0 with ShadowCount n = a shadow-only caster (cheaper geometry casting for objects
    /// drawn elsewhere, e.g. LOD1 trees casting for LOD0 ones). Shadow passes draw [0, ShadowCount), colour passes
    /// [0, Count): order the instances so both ranges are prefixes. Components with a ShadowCount are never auto-batched.</summary>
    public int? ShadowCount
    {
        get => _shadowCount; set => _shadowCount = value is int v ? Math.Clamp(v, 0, Capacity) : null;
    }
    private int? _shadowCount;
    /// <summary>[malleus-flora] Instances the shadow passes draw.</summary>
    internal int ShadowInstances => _shadowCount ?? _count;

    // [malleus-fixes] per-cascade shadow LOD and range (MALLEUS full flora shadows, docs/native/shadows.md "Per-cascade casters")
    /// <summary>Shadow LOD: a cheaper mesh drawn instead of <see cref="Mesh"/> into the sun cascades from
    /// <see cref="ShadowMeshFromCascade"/> on (their texels are coarser), with this component's instances and per-instance
    /// attributes. Null = <see cref="Mesh"/>. Point and spot shadows always draw <see cref="Mesh"/>.</summary>
    public Mesh? ShadowMesh
    {
        get; set;
    }
    /// <summary>The first sun cascade that draws <see cref="ShadowMesh"/> (default 1: the near cascade keeps full detail).</summary>
    public int ShadowMeshFromCascade { get; set; } = 1;
    /// <summary>Instances drawn into the sun cascades from 1 on: [0, n) of the shadow range — null = the whole shadow range.
    /// Order the instances so the ones whose shadows can fall beyond the near cascade come first (cascade 0 and the other
    /// shadow passes draw the whole shadow range).</summary>
    public int? FarCascadeShadowCount
    {
        get => _farCascadeCount; set => _farCascadeCount = value is int v ? Math.Clamp(v, 0, Capacity) : null;
    }
    private int? _farCascadeCount;
    /// <summary>Instances one sun cascade draws (cascade &lt; 0: a point / spot pass).</summary>
    internal int ShadowInstancesFor(int cascade) => cascade >= 1 && _farCascadeCount is int f ? Math.Min(f, ShadowInstances) : ShadowInstances;
    /// <summary>The mesh one sun cascade draws.</summary>
    internal Mesh ShadowMeshFor(int cascade) => ShadowMesh != null && cascade >= ShadowMeshFromCascade ? ShadowMesh : Mesh;
    /// <summary>[malleus-flora] Instances uploaded (both ranges).</summary>
    internal int UploadInstances => _shadowCount is int s && s > _count ? s : _count;

    /// <summary>16 floats per instance: the local matrix in System.Numerics memory order (M11..M44 — the same floats as a
    /// three.js <c>instanceMatrix</c> column-major array).</summary>
    public float[] MatrixData
    {
        get; private set;
    }
    /// <summary>Per-instance colour floats (<see cref="ColorStride"/> each), or null for none (shaders read white).</summary>
    public float[]? ColorData
    {
        get; private set;
    }
    public int ColorStride { get; private set; } = 4;
    /// <summary>False: never frustum-culled (instances moved by a shader).</summary>
    public bool FrustumCulled = true;
    /// <summary>[wyrdmark-terrain] World bounds of instances a vertex hook places (their matrices don't say where they are — the
    /// terrain's CDLOD nodes): when set, every view (the camera, each sun cascade, spot and point faces) culls the component by
    /// these bounds instead of the matrices' and the mesh's culling flag, so a shadow caster a view can't see costs it nothing.
    /// Null (default) = as before. Needs <see cref="FrustumCulled"/>.</summary>
    public Bounds? CullBounds
    {
        get; set;
    }
    /// <summary>[three] The point (owner-local) the three.js render list sorts this object by — three uses the
    /// InstancedMesh's own <c>boundingSphere.center</c> (computed once, when first rendered). Null = the centre of the
    /// instances' current world bounds.</summary>
    internal Vector3? SortCentre;
    /// <summary>[three] The source data version this component last took (per component: one three object can alternate
    /// between component sets, one per program variant) and the source object it came from.</summary>
    internal int SyncVersion = int.MinValue, SyncColorVersion = int.MinValue;
    internal object? SyncSource;

    private List<MeshAttribute>? _instanceAttributes;
    internal int MatrixVersion, ColorVersion;
    // [malleus-perf2] the cascades' static-caster cache (MeshRenderer.ShadowCache.cs)
    internal Matrix4x4 ScWorld; internal Mesh? ScMesh, ScShadowMesh; internal Material? ScMat;
    internal (int, int, int, int, int, int) ScMeshVersion;
    internal int ScMatrixVersion, ScFaces, ScShadowN, ScFarN, ScStill, ScFrame = int.MinValue; internal long ScEpoch;
    internal int UploadedMatrixVersion = -1, UploadedColorVersion = -1, UploadedCount = -1;
    internal Matrix4x4 UploadedOwnerWorld;
    internal uint MatrixVbo, ColorVbo;
    internal Bounds WorldBounds;
    internal bool HasBounds;
    private float[] _staging = Array.Empty<float>();

    public InstancedMeshComponent(Mesh mesh, Material material, int capacity) : base(new ImcData())
    {
        Mesh = mesh;
        _material = MaterialManager.Acquire(material);
        _holds = true;
        MatrixData = new float[Math.Max(capacity, 0) * 16];
        for (int i = 0; i < capacity; i++)
        {
            MatrixData[i * 16] = 1;
            MatrixData[i * 16 + 5] = 1;
            MatrixData[i * 16 + 10] = 1;
            MatrixData[i * 16 + 15] = 1;
        }
        _count = capacity;
    }

    /// <summary>Use <paramref name="data"/> (16 floats per instance) as the matrix storage — no copy (the three layer
    /// shares an <c>InstancedMesh.instanceMatrix</c> array this way).</summary>
    public void SetMatrixData(float[] data)
    {
        MatrixData = data;
        if (_count > Capacity)
            _count = Capacity;
        MatrixVersion++;
    }
    /// <summary>Use <paramref name="data"/> as the colour storage (<paramref name="stride"/> = 3 or 4 floats per instance), or null for none.</summary>
    public void SetColorData(float[]? data, int stride = 4)
    {
        ColorData = data;
        ColorStride = stride;
        ColorVersion++;
    }

    public void SetMatrixAt(int index, in Matrix4x4 m)
    {
        MemoryMarshal.Write(MemoryMarshal.AsBytes(MatrixData.AsSpan(index * 16, 16)), in m);
        MatrixVersion++;
    }
    public Matrix4x4 GetMatrixAt(int index) => MemoryMarshal.Read<Matrix4x4>(MemoryMarshal.AsBytes(MatrixData.AsSpan(index * 16, 16)));
    public void SetColorAt(int index, Vector3 rgb) => SetColorAt(index, new Vector4(rgb, 1f));
    public void SetColorAt(int index, Color c) => SetColorAt(index, c.ToVector4());
    public void SetColorAt(int index, Vector4 rgba)
    {
        if (ColorData == null)
        {
            ColorData = new float[Capacity * 4];
            Array.Fill(ColorData, 1f);
            ColorStride = 4;
        }
        int o = index * ColorStride;
        ColorData[o] = rgba.X;
        ColorData[o + 1] = rgba.Y;
        ColorData[o + 2] = rgba.Z;
        if (ColorStride == 4)
            ColorData[o + 3] = rgba.W;
        ColorVersion++;
    }
    public void MarkMatricesDirty() => MatrixVersion++;
    public void MarkColorsDirty() => ColorVersion++;

    /// <summary>A per-instance custom attribute (1–4 floats per instance) owned by this component; shaders read it by
    /// name. Edit <see cref="MeshAttribute.Data"/> then <see cref="MeshAttribute.MarkDirty"/>.</summary>
    public MeshAttribute SetInstanceAttribute(string name, int itemSize, float[]? data = null)
    {
        _instanceAttributes ??= new();
        var existing = _instanceAttributes.Find(a => a.Name == name);
        if (existing != null && existing.ItemSize == itemSize)
        {
            if (data != null)
                existing.SetData(data);
            return existing;
        }
        if (existing != null)
        {
            existing.Delete(Gfx.Ctx);
            _instanceAttributes.Remove(existing);
        }
        var a = new MeshAttribute(name, data ?? new float[Capacity * itemSize], itemSize, perInstance: true);
        _instanceAttributes.Add(a);
        return a;
    }
    public MeshAttribute? FindInstanceAttribute(string name)
    {
        var l = _instanceAttributes;   // (a loop: Find with a lambda allocated a closure on every draw)
        if (l == null)
            return null;
        for (int i = 0; i < l.Count; i++)
        if (l[i].Name == name)
            return l[i];
        return null;
    }
    /// <summary>[batching] True when the component carries per-instance custom attributes (never batched).</summary>
    internal bool HasInstanceAttributes => _instanceAttributes is { Count: > 0 };
    /// <summary>[batching] True when the only per-instance custom attribute is <paramref name="name"/>.</summary>
    internal bool OnlyInstanceAttribute(string name) => _instanceAttributes is { Count: 1 } l && l[0].Name == name;
    /// <summary>[batching] The uploaded per-instance data (<see cref="Mesh.FloatsPerInstance"/> floats each: world matrix,
    /// normal matrix), valid after <see cref="Prepare"/>.</summary>
    internal float[] Staging => _staging;
    /// <summary>[batching] Bumped whenever <see cref="Prepare"/> rewrote <see cref="Staging"/>.</summary>
    internal int StagingVersion;

    /// <summary>Upload whatever changed (matrices combined with the owner's world matrix, normal matrices, colours) and
    /// refresh the world bounds. Called by the renderer before drawing; cheap when nothing changed.</summary>
    internal unsafe void Prepare(GfxContext gl, in Matrix4x4 ownerWorld)
    {
        if (MatrixVbo == 0)
            MatrixVbo = gl.GenBuffer();
        int count = UploadInstances;   // [malleus-flora] colour and shadow ranges
        if (UploadedMatrixVersion != MatrixVersion || UploadedCount != count || UploadedOwnerWorld != ownerWorld)
        {
            int need = count * Mesh.FloatsPerInstance;
            if (_staging.Length < need)
                _staging = new float[Math.Max(need, _staging.Length * 2)];
            var lo = new Vector3(float.MaxValue);
            var hi = new Vector3(float.MinValue);
            if (count >= ParallelPrepareMin)
                StageParallel(count, ownerWorld, out lo, out hi);   // [malleus-flora]
            else
                StageRange(0, count, ownerWorld, out lo, out hi);
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, MatrixVbo);
            fixed (float* p = _staging)
            {
                gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(Math.Max(need, 1) * sizeof(float)), p, BufferUsageARB.DynamicDraw);
                RenderStats.Upload(need * 4L);
            }
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
            HasBounds = count > 0;
            WorldBounds = HasBounds ? new Bounds(lo, hi) : default;
            UploadedMatrixVersion = MatrixVersion;
            UploadedCount = count;
            UploadedOwnerWorld = ownerWorld;
            StagingVersion++;
        }
        if (ColorData != null && UploadedColorVersion != ColorVersion)
        {
            if (ColorVbo == 0)
                ColorVbo = gl.GenBuffer();
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, ColorVbo);
            fixed (float* p = ColorData)
            {
                gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(ColorData.Length * sizeof(float)), p, BufferUsageARB.DynamicDraw);
                RenderStats.Upload(ColorData.Length * 4L);
            }
            gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
            UploadedColorVersion = ColorVersion;
            StagingVersion++;
        }
    }

    // [malleus-flora] parallel staging of big uploads
    /// <summary>Uploads of at least this many instances compute their world / normal matrices and bounds on the thread pool.</summary>
    public static int ParallelPrepareMin = 8192;
    private const int PrepareChunk = 2048;
    private Vector3[] _chunkLo = Array.Empty<Vector3>(), _chunkHi = Array.Empty<Vector3>();
    /// <summary>Big pools (streamed foliage refills thousands of instances at once): the per-instance world / normal matrix +
    /// bounds pass in parallel chunks, merged after. A method of its own: the lambda's closure is allocated at the start of
    /// the method declaring the captured locals — inside Prepare it cost every draw ~90 B of garbage.</summary>
    private void StageParallel(int count, Matrix4x4 ownerWorld, out Vector3 lo, out Vector3 hi)
    {
        int chunks = (count + PrepareChunk - 1) / PrepareChunk;
        if (_chunkLo.Length < chunks)
        {
            _chunkLo = new Vector3[chunks];
            _chunkHi = new Vector3[chunks];
        }
        System.Threading.Tasks.Parallel.For(0, chunks, c =>
        {
            int i0 = c * PrepareChunk, i1 = Math.Min(count, i0 + PrepareChunk);
            StageRange(i0, i1, ownerWorld, out _chunkLo[c], out _chunkHi[c]);
        });
        lo = new Vector3(float.MaxValue);
        hi = new Vector3(float.MinValue);
        for (int c = 0; c < chunks; c++)
        {
            lo = Vector3.Min(lo, _chunkLo[c]);
            hi = Vector3.Max(hi, _chunkHi[c]);
        }
    }
    /// <summary>World matrix, normal matrix and bounds of instances [i0, i1) into the staging buffer.</summary>
    private void StageRange(int i0, int i1, Matrix4x4 ownerWorld, out Vector3 lo, out Vector3 hi)
    {
        bool identity = ownerWorld.IsIdentity;
        var meshMin = Mesh.BoundsMin;
        var meshMax = Mesh.BoundsMax;
        lo = new Vector3(float.MaxValue);
        hi = new Vector3(float.MinValue);
        var mats = MemoryMarshal.Cast<float, Matrix4x4>(MatrixData.AsSpan(0, i1 * 16));
        var st = _staging;
        for (int i = i0; i < i1; i++)
        {
            var m = identity ? mats[i] : mats[i] * ownerWorld;
            int o = i * Mesh.FloatsPerInstance;
            MemoryMarshal.Write(MemoryMarshal.AsBytes(st.AsSpan(o, 16)), in m);
            var n = Matrix4x4.Invert(m, out var inv) ? Matrix4x4.Transpose(inv) : m;
            st[o + 16] = n.M11;
            st[o + 17] = n.M12;
            st[o + 18] = n.M13;
            st[o + 19] = n.M21;
            st[o + 20] = n.M22;
            st[o + 21] = n.M23;
            st[o + 22] = n.M31;
            st[o + 23] = n.M32;
            st[o + 24] = n.M33;
            var b = Frustum.TransformBounds(new Bounds(meshMin, meshMax), m);
            lo = Vector3.Min(lo, b.Min);
            hi = Vector3.Max(hi, b.Max);
        }
    }

    /// <summary>Bind this component's instance streams on its mesh (matrices 5–11, colour 13).</summary>
    internal void Bind() => Mesh.BindInstanceBuffer(MatrixVbo, ColorData != null ? ColorVbo : 0, ColorStride);
    /// <summary>[malleus-fixes] Bind this component's instance streams on another mesh (<see cref="ShadowMesh"/>).</summary>
    internal void BindOn(Mesh m) => m.BindInstanceBuffer(MatrixVbo, ColorData != null ? ColorVbo : 0, ColorStride);

    public override void Load()
    {
        if (_holds)
            return;
        MaterialManager.Acquire(_material);
        _holds = true;
    }

    public override void Unload()
    {
        if (_holds)
        {
            _holds = false;
            MaterialManager.Release(_material);
        }
        var gl = Gfx.Ctx;
        Mesh.ForgetInstanceStreams(_instanceAttributes);   // its buffers are about to be deleted
        if (MatrixVbo != 0)
            gl.DeleteBuffer(MatrixVbo);
        if (ColorVbo != 0)
            gl.DeleteBuffer(ColorVbo);
        MatrixVbo = ColorVbo = 0;
        UploadedMatrixVersion = UploadedColorVersion = -1;
        if (_instanceAttributes != null)
        foreach (var a in _instanceAttributes)
            a.Delete(gl);
    }

    private sealed class ImcData : IComponentData
    {
        public string Name { get; set; } = "instancedMesh";
        public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }
}

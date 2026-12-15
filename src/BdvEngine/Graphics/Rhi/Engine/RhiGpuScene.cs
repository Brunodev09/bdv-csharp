using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace BdvEngine.Rhi;

/// <summary>
/// [wave 3 perf] The GPU scene of one <see cref="MeshRenderer"/> on WebGPU (docs/WEBGPU.md, package 11): persistent per-object
/// data on the GPU, culled on the GPU, drawn with indirect draws.
/// <list type="bullet">
/// <item><b>Records.</b> Every plain opaque <see cref="MeshComponent"/> the renderer collects owns a slot: its instance record
/// (model matrix + normal matrix, the layout of the engine's instanced programs: <see cref="Mesh.FloatsPerInstance"/>
/// floats) and its cull record (world AABB centre + extents exactly as <see cref="Frustum.Intersects"/> sees them, flags,
/// draw bucket). A record is rewritten only when its world matrix, mesh bounds, mesh or material changed: a static
/// object costs a 64-byte compare per frame and nothing on the GPU side. Changed records travel as one dense patch
/// array (one upload) that a compute dispatch scatters into the persistent buffers.</item>
/// <item><b>Buckets.</b> (mesh, material) pairs: one indirect draw each per pass, with the material's instanced program.</item>
/// <item><b>Culling.</b> A compute dispatch tests every live record against the camera frustum and the sun's light frustum
/// (the same plane test as the CPU, same planes) and appends the visible instance records of each bucket into a compacted
/// instance buffer (atomic counters in the bucket's DrawIndexedIndirect arguments). Three outputs: camera, shadow casters
/// (all, or the dynamic ones when the static shadow cache is used) and static shadow casters (only on cache bakes).</item>
/// <item><b>Static shadow cache</b> (<see cref="MeshRenderer"/>): records unchanged for <see cref="StaticFrames"/> frames are
/// baked into a cached depth map; <see cref="StaticDirty"/> says the baked set changed.</item>
/// </list>
/// The CPU never reads anything back (except for the culling check, <see cref="CheckVisible"/>).
/// </summary>
internal sealed class RhiGpuScene : IDisposable
{
    public const int InstFloats = 25;     // Mesh.FloatsPerInstance: model (16) + normal matrix (9)
    public const int ObjFloats = 8;       // centre.xyz + flags, extents.xyz + bucket
    private const int PatchFloats = 40;   // slot, 3 pad, 25 instance, 8 cull, 3 pad (160 bytes)
    public const int Outputs = 5;         // 0 camera, 1 shadow casters (all / dynamic), 2 static shadow casters (bakes);
                                          // [shadows] with sun cascades: 1 + c = the casters of cascade c (c < MaxCascades)
    /// <summary>[shadows] Sun cascades the compute cull can serve (outputs 1 … 4).</summary>
    public const int MaxCascades = 4;
    public const uint FlagLive = 1, FlagCasts = 2, FlagStatic = 4, FlagNoCull = 8;
    /// <summary>Frames a record must stay unchanged before it counts as static (shadow cache).</summary>
    public const int StaticFrames = 30;

    private readonly RhiGl _gl;
    private readonly GpuDevice _d;

    // ── records (CPU mirror) ──
    private struct Rec
    {
        public Matrix4x4 World;
        public Vector3 BMin, BMax;
        public Mesh? Mesh;
        public Material? Mat;
        public MeshComponent? Comp;
        public int Bucket, LastSeen, Unchanged;
        public uint Flags;
        public bool Live, BakedStatic;
    }
    private Rec[] _recs = new Rec[256];
    private float[] _inst = new float[256 * InstFloats];
    private float[] _obj = new float[256 * ObjFloats];
    private int _high;                                  // slots in use: [0, _high)
    private readonly Stack<int> _free = new();
    private readonly Dictionary<MeshComponent, int> _foreign = new(ReferenceEqualityComparer.Instance);   // components another scene owns
    private int _frame;
    private readonly List<int> _dirty = new();
    private bool[] _isDirty = new bool[256];

    // ── buckets ──
    internal sealed class Bucket
    {
        public Mesh Mesh = null!;
        public Material Mat = null!;
        public int Count, Base, FirstIndex, IndexCount, Casters;
        public bool Index32;
        /// <summary>The renderer's eligibility verdict for this (mesh, material) and the frame it was made in.</summary>
        public int OkFrame = -1;
        public bool Ok;
        /// <summary>Eligible objects of this pair the renderer saw this frame / the frame before (its lane choice).</summary>
        public int SeenNow, SeenLast, SeenFrame = -1;
    }
    private readonly List<Bucket> _buckets = new();
    private readonly Dictionary<(Mesh, Material), int> _bucketOf = new();
    private bool _bucketsDirty = true;
    public IReadOnlyList<Bucket> Buckets => _buckets;

    // ── static shadow cache bookkeeping ──
    /// <summary>A record baked into the static shadow cache changed (moved, left, changed mesh / material) since the bake.</summary>
    public bool StaticDirty
    {
        get; private set;
    }
    /// <summary>Casting records unchanged for <see cref="StaticFrames"/> frames that the last bake did not include.</summary>
    public int Promotable
    {
        get; private set;
    }
    public int LiveCount
    {
        get; private set;
    }
    public int CasterCount
    {
        get; private set;
    }

    // ── GPU ──
    private int _cap;                                   // slot capacity of the GPU buffers
    private GpuBuffer? _src, _objs, _vis, _patch, _args, _argsTemplate, _cullU;
    private uint _outName;                              // GL buffer: Outputs × cap compacted instance records (vertex input)
    private GpuBuffer? _outGpu;
    private float[] _patchData = new float[64 * PatchFloats];
    private GpuComputePipeline? _scatter, _cull;
    private GpuBindGroupLayout? _bgl;
    private GpuBindGroup? _group;
    private bool _templateDirty = true;
    private long _usedSerial = -1;

    /// <summary>GL buffer name of the compacted instance records (bind it to a mesh with <see cref="Mesh.BindInstanceBuffer"/>).</summary>
    public uint InstanceBuffer => _outName;
    public GpuBuffer? Args => _args;
    /// <summary>Byte offset of bucket <paramref name="b"/>'s DrawIndexedIndirect arguments for output <paramref name="output"/>.</summary>
    public ulong ArgsOffset(int output, int b) => (ulong)((output * _buckets.Count + b) * 20);

    public RhiGpuScene(RhiGl gl)
    {
        _gl = gl;
        _d = gl.Device;
    }

    public static bool Supported(GpuDevice d) => d.Caps.Compute && d.Caps.IndirectFirstInstance && d.Backend == GraphicsBackend.WebGpu;

    // ── per frame: records ──

    /// <summary>Start collecting this render's records. If the scene was already used by the open encoder (a second
    /// render in one submission), submit first: this render's uploads must not land under the earlier one's draws.</summary>
    public void BeginFrame(int frame)
    {
        if (_usedSerial == _gl.Serial && _gl.EncoderOpen)
            _gl.Flush();
        _frame = frame;
        _dirty.Clear();
    }

    /// <summary>This frame's record for <paramref name="comp"/> (world matrix, mesh, material); rewritten only when one of
    /// them (or the mesh's bounds) changed.</summary>
    public void Touch(MeshComponent comp, in Matrix4x4 world, Mesh mesh, Material mat, bool casts)
    {
        int slot;
        if (ReferenceEquals(comp.GpuScene, this))
            slot = comp.GpuSlot;
        else if (comp.GpuScene == null)
        {
            slot = Alloc();
            comp.GpuScene = this;
            comp.GpuSlot = slot;
            _recs[slot].Comp = comp;
        }
        else if (!_foreign.TryGetValue(comp, out slot))
        {
            slot = Alloc();
            _foreign[comp] = slot;
            _recs[slot].Comp = comp;
        }
        ref var r = ref _recs[slot];
        bool changed = !r.Live || r.World != world || r.BMin != mesh.BoundsMin || r.BMax != mesh.BoundsMax;
        if (!ReferenceEquals(r.Mesh, mesh) || !ReferenceEquals(r.Mat, mat))
        {
            if (r.Live && r.Bucket >= 0)
            {
                _buckets[r.Bucket].Count--;
                if ((r.Flags & FlagCasts) != 0)
                    _buckets[r.Bucket].Casters--;
            }
            r.Mesh = mesh;
            r.Mat = mat;
            r.Bucket = BucketOf(mesh, mat);
            r.Live = false;   // re-added to its bucket below
            changed = true;
        }
        uint flags = FlagLive | (casts ? FlagCasts : 0) | (mesh.FrustumCulled ? 0 : FlagNoCull) | (r.BakedStatic ? FlagStatic : 0);
        if (changed)
        {
            if (r.BakedStatic)
            {
                StaticDirty = true;
                r.BakedStatic = false;
                flags &= ~FlagStatic;
            }
            r.Unchanged = 0;
            r.World = world;
            r.BMin = mesh.BoundsMin;
            r.BMax = mesh.BoundsMax;
            WriteInstance(slot, world);
            var b = Frustum.TransformBounds(new Bounds(mesh.BoundsMin, mesh.BoundsMax), world);
            var c = b.Center;
            var e = b.Extents;
            int o = slot * ObjFloats;
            _obj[o] = c.X;
            _obj[o + 1] = c.Y;
            _obj[o + 2] = c.Z;
            _obj[o + 4] = e.X;
            _obj[o + 5] = e.Y;
            _obj[o + 6] = e.Z;
            _obj[o + 7] = BitConverter.Int32BitsToSingle(r.Bucket);
            MarkDirty(slot);
        }
        else if (r.Unchanged < int.MaxValue)
            r.Unchanged++;
        if (!r.Live)
        {
            r.Live = true;
            _buckets[r.Bucket].Count++;
            if (casts)
                _buckets[r.Bucket].Casters++;
            _bucketsDirty = true;
        }
        else if (((r.Flags & FlagCasts) != 0) != casts)
        {
            _buckets[r.Bucket].Casters += casts ? 1 : -1;
            if (r.BakedStatic)
            {
                StaticDirty = true;
                r.BakedStatic = false;
                flags &= ~FlagStatic;
            }
        }
        if (flags != r.Flags)
        {
            r.Flags = flags;
            _obj[slot * ObjFloats + 3] = BitConverter.UInt32BitsToSingle(flags);
            MarkDirty(slot);
        }
        r.LastSeen = _frame;
    }

    /// <summary>This frame's live shadow-casting records (world, mesh, material), for passes the compute cull does not
    /// cover (spot-light shadow maps: MeshRenderer culls them on the CPU against the spot's frustum).</summary>
    public void AppendCasters(List<(Matrix4x4 world, Mesh mesh, Material mat)> into)
    {
        for (int s = 0; s < _high; s++)
        {
            ref var r = ref _recs[s];
            if (r.Live && r.LastSeen == _frame && (r.Flags & FlagCasts) != 0 && r.Mesh != null && r.Mat != null)
                into.Add((r.World, r.Mesh, r.Mat));
        }
    }

    /// <summary>[shadows] This frame's live shadow-casting records whose stored world bounds touch <paramref name="f"/> (or all of
    /// them when <paramref name="culling"/> is off or a record never culls): passes the compute cull does not cover.</summary>
    public void AppendCastersIn(in Frustum f, bool culling, List<(Matrix4x4 world, Mesh mesh, Material mat)> into)
    {
        for (int s = 0; s < _high; s++)
        {
            ref var r = ref _recs[s];
            if (!r.Live || r.LastSeen != _frame || (r.Flags & FlagCasts) == 0 || r.Mesh == null || r.Mat == null)
                continue;
            if (culling && (r.Flags & FlagNoCull) == 0)
            {
                int o = s * ObjFloats;
                var b = Bounds.FromCenterExtents(new Vector3(_obj[o], _obj[o + 1], _obj[o + 2]), new Vector3(_obj[o + 4], _obj[o + 5], _obj[o + 6]));
                if (!f.Intersects(b))
                    continue;
            }
            into.Add((r.World, r.Mesh, r.Mat));
        }
    }

    /// <summary>[shadows] Live shadow-casting records whose stored world bounds reach within <paramref name="radius"/> of
    /// <paramref name="center"/> (a point light's range), appended to <paramref name="into"/>.</summary>
    public void AppendCastersNear(Vector3 center, float radius, bool culling, List<(Matrix4x4 world, Mesh mesh, Material mat)> into)
    {
        for (int s = 0; s < _high; s++)
        {
            ref var r = ref _recs[s];
            if (!r.Live || r.LastSeen != _frame || (r.Flags & FlagCasts) == 0 || r.Mesh == null || r.Mat == null)
                continue;
            if (culling && (r.Flags & FlagNoCull) == 0)
            {
                int o = s * ObjFloats;
                var d = Vector3.Max(Vector3.Abs(center - new Vector3(_obj[o], _obj[o + 1], _obj[o + 2])) - new Vector3(_obj[o + 4], _obj[o + 5], _obj[o + 6]), Vector3.Zero);
                if (d.LengthSquared() > radius * radius)
                    continue;
            }
            into.Add((r.World, r.Mesh, r.Mat));
        }
    }

    /// <summary>After the collect: records not seen this frame leave (their slots are freed), the bucket table is refreshed.</summary>
    public void EndCollect()
    {
        int live = 0, casters = 0, promotable = 0;
        for (int s = 0; s < _high; s++)
        {
            ref var r = ref _recs[s];
            if (r.Comp == null)
                continue;
            if (r.LastSeen != _frame)
            {
                if (r.Live)
                {
                    _buckets[r.Bucket].Count--;
                    if ((r.Flags & FlagCasts) != 0)
                        _buckets[r.Bucket].Casters--;
                    _bucketsDirty = true;
                    if (r.BakedStatic)
                        StaticDirty = true;
                }
                // free the slot: the record goes dark on the GPU (flags 0)
                if (ReferenceEquals(r.Comp.GpuScene, this))
                {
                    r.Comp.GpuScene = null;
                    r.Comp.GpuSlot = -1;
                }
                else
                    _foreign.Remove(r.Comp);
                r = default;
                r.Bucket = -1;
                _obj[s * ObjFloats + 3] = 0f;
                MarkDirty(s);
                _free.Push(s);
                continue;
            }
            live++;
            if ((r.Flags & FlagCasts) != 0)
            {
                casters++;
                if (!r.BakedStatic && r.Unchanged >= StaticFrames)
                    promotable++;
            }
        }
        LiveCount = live;
        CasterCount = casters;
        Promotable = promotable;
        // bucket ranges / index ranges (a draw range or an index upload can change a mesh's range)
        for (int b = 0; b < _buckets.Count; b++)
        {
            var k = _buckets[b];
            k.Mesh.IndirectRange(out int fi, out int n, out bool i32);
            if (fi != k.FirstIndex || n != k.IndexCount || i32 != k.Index32)
            {
                k.FirstIndex = fi;
                k.IndexCount = n;
                k.Index32 = i32;
                _templateDirty = true;
            }
        }
        if (_bucketsDirty)
        {
            int baseAt = 0;
            foreach (var k in _buckets)
            {
                if (k.Base != baseAt)
                    _templateDirty = true;
                k.Base = baseAt;
                baseAt += Math.Max(0, k.Count);
            }
            _bucketsDirty = false;
            _templateDirty = true;
        }
    }

    /// <summary>Mark which casting records the next static shadow bake includes (unchanged for <see cref="StaticFrames"/>
    /// frames); the others are drawn per frame. Call before <see cref="RecordCull"/> on a bake frame.</summary>
    public void MarkStaticForBake()
    {
        for (int s = 0; s < _high; s++)
        {
            ref var r = ref _recs[s];
            if (!r.Live)
                continue;
            bool st = (r.Flags & FlagCasts) != 0 && r.Unchanged >= StaticFrames;
            if (st == r.BakedStatic)
                continue;
            r.BakedStatic = st;
            r.Flags = st ? r.Flags | FlagStatic : r.Flags & ~FlagStatic;
            _obj[s * ObjFloats + 3] = BitConverter.UInt32BitsToSingle(r.Flags);
            MarkDirty(s);
        }
        StaticDirty = false;
        Promotable = 0;
    }

    /// <summary>Forget the baked static set (the cache was dropped): every record draws as dynamic until the next bake.</summary>
    public void ClearStatic()
    {
        for (int s = 0; s < _high; s++)
        {
            ref var r = ref _recs[s];
            if (!r.BakedStatic)
                continue;
            r.BakedStatic = false;
            r.Flags &= ~FlagStatic;
            _obj[s * ObjFloats + 3] = BitConverter.UInt32BitsToSingle(r.Flags);
            MarkDirty(s);
        }
        StaticDirty = false;
    }

    /// <summary>The bucket of <paramref name="comp"/>'s record when it already has this mesh and material (no lookup), else
    /// the pair's bucket (created on first use).</summary>
    public int BucketFor(MeshComponent comp, Mesh mesh, Material mat)
    {
        if (ReferenceEquals(comp.GpuBucketScene, this))
            return comp.GpuBucket;   // (a component's mesh / material are fixed)
        int b = BucketOf(mesh, mat);
        if (comp.GpuBucketScene == null)
        {
            comp.GpuBucketScene = this;
            comp.GpuBucket = b;
        }
        return b;
    }

    private int BucketOf(Mesh mesh, Material mat)
    {
        if (_bucketOf.TryGetValue((mesh, mat), out int b))
            return b;
        b = _buckets.Count;
        mesh.IndirectRange(out int fi, out int n, out bool i32);
        _buckets.Add(new Bucket { Mesh = mesh, Mat = mat, FirstIndex = fi, IndexCount = n, Index32 = i32 });
        _bucketOf[(mesh, mat)] = b;
        _bucketsDirty = true;
        return b;
    }

    private int Alloc()
    {
        int s = _free.Count > 0 ? _free.Pop() : _high++;
        if (s >= _recs.Length)
        {
            int cap = _recs.Length * 2;
            Array.Resize(ref _recs, cap);
            Array.Resize(ref _inst, cap * InstFloats);
            Array.Resize(ref _obj, cap * ObjFloats);
            Array.Resize(ref _isDirty, cap);
        }
        _recs[s] = default;
        _recs[s].Bucket = -1;
        return s;
    }

    private void MarkDirty(int slot)
    {
        if (_isDirty[slot])
            return;
        _isDirty[slot] = true;
        _dirty.Add(slot);
    }

    private void WriteInstance(int slot, in Matrix4x4 m)
    {
        var d = _inst.AsSpan(slot * InstFloats, InstFloats);
        d[0] = m.M11;
        d[1] = m.M12;
        d[2] = m.M13;
        d[3] = m.M14;
        d[4] = m.M21;
        d[5] = m.M22;
        d[6] = m.M23;
        d[7] = m.M24;
        d[8] = m.M31;
        d[9] = m.M32;
        d[10] = m.M33;
        d[11] = m.M34;
        d[12] = m.M41;
        d[13] = m.M42;
        d[14] = m.M43;
        d[15] = m.M44;
        // the normal matrix exactly as MeshRenderer.UploadInstances computes it for the instanced programs
        var n = Matrix4x4.Invert(m, out var inv) ? Matrix4x4.Transpose(inv) : m;
        d[16] = n.M11;
        d[17] = n.M12;
        d[18] = n.M13;
        d[19] = n.M21;
        d[20] = n.M22;
        d[21] = n.M23;
        d[22] = n.M31;
        d[23] = n.M32;
        d[24] = n.M33;
    }

    // ── per frame: GPU ──

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct CullU
    {
        public fixed float Cam[24];
        public fixed float Light[24];
        public uint Count, Buckets, Mode, ShadowMode, Cap, Check, Patches, Cascades;
        public fixed float Casc[24 * MaxCascades];   // [shadows] the cascades' planes (6 each)
    }

    /// <summary>Upload this frame's patches / bucket arguments and record the scatter + cull compute pass into the context's
    /// encoder (before the frame's render passes). <paramref name="light"/> null = no shadow pass. <paramref name="shadowMode"/>:
    /// 0 = every visible caster to output 1; 1 = dynamic casters to output 1 (static ones are in the cache); 2 = bake:
    /// static casters to output 2, dynamic ones to output 1.</summary>
    public unsafe void RecordCull(in Frustum cam, Frustum? light, bool culling, int shadowMode, bool check = false)
        => RecordCull(cam, light, culling, shadowMode, default, check);

    /// <summary>[shadows] <see cref="RecordCull(in Frustum, Frustum?, bool, int, bool)"/> with sun cascades: each caster inside
    /// cascade c's box goes to output 1 + c (<paramref name="light"/> must then be null: the cascades replace the box).</summary>
    public unsafe void RecordCull(in Frustum cam, Frustum? light, bool culling, int shadowMode, ReadOnlySpan<Frustum> cascades, bool check = false)
    {
        EnsureCapacity();
        // dirty records → one dense patch array (scattered on the GPU)
        int np = _dirty.Count;
        if (np > 0)
        {
            if (_patchData.Length < np * PatchFloats)
                _patchData = new float[Math.Max(np, _patchData.Length / PatchFloats * 2) * PatchFloats];
            for (int k = 0; k < np; k++)
            {
                int s = _dirty[k];
                _isDirty[s] = false;
                var p = _patchData.AsSpan(k * PatchFloats, PatchFloats);
                p[0] = BitConverter.Int32BitsToSingle(s);
                _inst.AsSpan(s * InstFloats, InstFloats).CopyTo(p[4..]);
                _obj.AsSpan(s * ObjFloats, ObjFloats).CopyTo(p[(4 + InstFloats)..]);
            }
            EnsurePatchBuffer(np);
            _gl.Upload(_patch!, 0, MemoryMarshal.AsBytes(_patchData.AsSpan(0, np * PatchFloats)));
            _dirty.Clear();
        }
        if (_templateDirty)
            UploadTemplate();
        EnsurePipelines();   // (after the buffers that may have been recreated above)
        var u = new CullU
        {
            Count = (uint)_high,
            Buckets = (uint)_buckets.Count,
            Mode = (culling ? 1u : 0u) | (light != null ? 2u : 0u),
            ShadowMode = (uint)shadowMode,
            Cap = (uint)_cap,
            Check = check ? 1u : 0u,
            Patches = (uint)np,
            Cascades = (uint)Math.Min(cascades.Length, MaxCascades)
        };
        Span<Vector4> planes = stackalloc Vector4[6];
        cam.CopyPlanes(planes);
        for (int i = 0; i < 6; i++)
        {
            u.Cam[i * 4] = planes[i].X;
            u.Cam[i * 4 + 1] = planes[i].Y;
            u.Cam[i * 4 + 2] = planes[i].Z;
            u.Cam[i * 4 + 3] = planes[i].W;
        }
        if (light is { } lf)
        {
            lf.CopyPlanes(planes);
            for (int i = 0; i < 6; i++)
            {
                u.Light[i * 4] = planes[i].X;
                u.Light[i * 4 + 1] = planes[i].Y;
                u.Light[i * 4 + 2] = planes[i].Z;
                u.Light[i * 4 + 3] = planes[i].W;
            }
        }
        for (int c = 0; c < (int)u.Cascades; c++)
        {
            cascades[c].CopyPlanes(planes);
            for (int i = 0; i < 6; i++)
            {
                int o = (c * 6 + i) * 4;
                u.Casc[o] = planes[i].X;
                u.Casc[o + 1] = planes[i].Y;
                u.Casc[o + 2] = planes[i].Z;
                u.Casc[o + 3] = planes[i].W;
            }
        }
        _gl.Upload(_cullU!, 0, MemoryMarshal.AsBytes(new ReadOnlySpan<CullU>(in u)));

        var enc = _gl.ComputeEncoder();
        if (_buckets.Count > 0)
            enc.CopyBufferToBuffer(_argsTemplate!, 0, _args!, 0, (ulong)(Outputs * _buckets.Count * 20));
        var cp = enc.BeginComputePass("gpu-scene");
        cp.SetBindGroup(0, _group!);
        if (np > 0)
        {
            cp.SetPipeline(_scatter!);
            cp.Dispatch((np + 63) / 64);
        }
        if (_high > 0 && _buckets.Count > 0)
        {
            cp.SetPipeline(_cull!);
            cp.Dispatch((_high + 63) / 64);
        }
        cp.End();
        _gl.MarkBufferUsed(_outName);
        _usedSerial = _gl.Serial;
    }

    /// <summary>[check] Read back which records the last cull found visible: bit 0 camera, bit 1 light (a blocking read:
    /// submits). Only valid after <see cref="RecordCull"/> with check = true.</summary>
    public (MeshComponent comp, uint vis)[] CheckVisible()
    {
        _gl.Flush();
        var bytes = _d.ReadBuffer(_vis!, 0, (ulong)Math.Max(4, _high * 4));
        var list = new List<(MeshComponent, uint)>();
        for (int s = 0; s < _high; s++)
            if (_recs[s].Comp is { } c && _recs[s].Live)
                list.Add((c, BitConverter.ToUInt32(bytes, s * 4)));
        return list.ToArray();
    }

    private void EnsureCapacity()
    {
        int need = Math.Max(256, _high);
        if (_src != null && need <= _cap)
            return;
        int cap = Math.Max(need, _cap * 2);
        foreach (var b in new[] { _src, _objs, _vis })
        if (b != null)
            _gl.Bury(b);
        _src = _d.CreateBuffer(new BufferDesc((ulong)(cap * InstFloats * 4), BufferUsage.Storage | BufferUsage.CopyDst, "gpu-scene.src"));
        _objs = _d.CreateBuffer(new BufferDesc((ulong)(cap * ObjFloats * 4), BufferUsage.Storage | BufferUsage.CopyDst, "gpu-scene.objs"));
        _vis = _d.CreateBuffer(new BufferDesc((ulong)(cap * 4), BufferUsage.Storage | BufferUsage.CopySrc, "gpu-scene.vis"));
        // the compacted output: a GL buffer, so meshes can bind it as their instance buffer (RhiGl owns its storage)
        var gl = Gfx.Ctx;
        if (_outName == 0)
            _outName = gl.GenBuffer();
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _outName);
        unsafe
        {
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(Outputs * cap * InstFloats * 4), null, BufferUsageARB.DynamicDraw);
        }
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        _outGpu = _gl.GpuBufferOf(_outName);
        _cap = cap;
        _group = null;
        _templateDirty = true;
        // the new buffers are empty: every live record goes out again
        for (int s = 0; s < _high; s++)
        if (_recs[s].Comp != null)
            MarkDirty(s);
    }

    private void EnsurePatchBuffer(int n)
    {
        ulong need = (ulong)(n * PatchFloats * 4);
        if (_patch != null && _patch.Size >= need)
            return;
        if (_patch != null)
            _gl.Bury(_patch);
        _patch = _d.CreateBuffer(new BufferDesc(Math.Max(need, (_patch?.Size ?? 0) * 2), BufferUsage.Storage | BufferUsage.CopyDst, "gpu-scene.patch"));
        _group = null;
    }

    private void UploadTemplate()
    {
        _templateDirty = false;
        int nb = _buckets.Count;
        if (nb == 0)
            return;
        ulong need = (ulong)(Outputs * nb * 20);
        if (_args == null || _args.Size < need)
        {
            if (_args != null)
            {
                _gl.Bury(_args);
                _gl.Bury(_argsTemplate);
            }
            ulong cap = Math.Max(need, (_args?.Size ?? 0) * 2);
            _args = _d.CreateBuffer(new BufferDesc(cap, BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDst | BufferUsage.CopySrc, "gpu-scene.args"));
            _argsTemplate = _d.CreateBuffer(new BufferDesc(cap, BufferUsage.CopySrc | BufferUsage.CopyDst, "gpu-scene.args0"));
            _group = null;
        }
        var t = new uint[Outputs * nb * 5];
        for (int o = 0; o < Outputs; o++)
            for (int b = 0; b < nb; b++)
            {
                var k = _buckets[b];
                int a = (o * nb + b) * 5;
                t[a] = (uint)k.IndexCount;
                t[a + 1] = 0;
                t[a + 2] = (uint)k.FirstIndex;
                t[a + 3] = 0;
                t[a + 4] = (uint)(o * _cap + k.Base);
            }
        _gl.Upload(_argsTemplate!, 0, MemoryMarshal.AsBytes(t.AsSpan()));
    }

    private void EnsurePipelines()
    {
        _cullU ??= _d.CreateBuffer(new BufferDesc(768, BufferUsage.Uniform | BufferUsage.CopyDst, "gpu-scene.cull"));   // [shadows] + cascade planes
        if (_patch == null)
            EnsurePatchBuffer(64);
        if (_args == null)
        {
            _templateDirty = true;
            UploadTemplateBuffersOnly();
        }
        if (_cull == null)
        {
            _bgl = _d.CreateBindGroupLayout(new BindGroupLayoutDesc
            {
                Entries = new[]
                {
                    BindGroupLayoutEntry.Uniform(0, ShaderStage.Compute),
                    BindGroupLayoutEntry.Storage(1, ShaderStage.Compute, readOnly: false),
                    BindGroupLayoutEntry.Storage(2, ShaderStage.Compute, readOnly: false),
                    BindGroupLayoutEntry.Storage(3, ShaderStage.Compute, readOnly: false),
                    BindGroupLayoutEntry.Storage(4, ShaderStage.Compute, readOnly: false),
                    BindGroupLayoutEntry.Storage(5, ShaderStage.Compute, readOnly: false),
                    BindGroupLayoutEntry.Storage(6, ShaderStage.Compute),
                },
                Label = "gpu-scene",
            });
            var layout = _d.CreatePipelineLayout(_bgl);
            var ms = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = Wgsl, EntryPoint = "scatter", Label = "gpu-scene.scatter" });
            var mc = _d.CreateShaderModule(new ShaderModuleDesc { Stage = ShaderStage.Compute, Wgsl = Wgsl, EntryPoint = "cull", Label = "gpu-scene.cull" });
            _scatter = _d.CreateComputePipeline(new ComputePipelineDesc { Layout = layout, Module = ms, Label = "gpu-scene.scatter" });
            _cull = _d.CreateComputePipeline(new ComputePipelineDesc { Layout = layout, Module = mc, Label = "gpu-scene.cull" });
        }
        var outGpu = _gl.GpuBufferOf(_outName);
        if (_group == null || !ReferenceEquals(outGpu, _outGpu))
        {
            _outGpu = outGpu;
            if (_group != null)
                _gl.Bury(_group);
            _group = _d.CreateBindGroup(new BindGroupDesc
            {
                Layout = _bgl!,
                Entries = new[]
                {
                    BindGroupEntry.Buf(0, _cullU), BindGroupEntry.Buf(1, _src!), BindGroupEntry.Buf(2, _objs!), BindGroupEntry.Buf(3, _args!),
                    BindGroupEntry.Buf(4, _outGpu!), BindGroupEntry.Buf(5, _vis!), BindGroupEntry.Buf(6, _patch!),
                },
                Label = "gpu-scene",
            });
        }
    }

    private void UploadTemplateBuffersOnly()
    {
        _args = _d.CreateBuffer(new BufferDesc(1024, BufferUsage.Storage | BufferUsage.Indirect | BufferUsage.CopyDst | BufferUsage.CopySrc, "gpu-scene.args"));
        _argsTemplate = _d.CreateBuffer(new BufferDesc(1024, BufferUsage.CopySrc | BufferUsage.CopyDst, "gpu-scene.args0"));
    }

    public void Dispose()
    {
        foreach (var b in new[] { _src, _objs, _vis, _patch, _args, _argsTemplate, _cullU })
            b?.Dispose();
        _group?.Dispose();
        if (_outName != 0)
            Gfx.Ctx.DeleteBuffer(_outName);
        _scatter?.Dispose();
        _cull?.Dispose();
        _bgl?.Dispose();
        for (int s = 0; s < _high; s++)
            if (_recs[s].Comp is { } c && ReferenceEquals(c.GpuScene, this))
            {
                c.GpuScene = null;
                c.GpuSlot = -1;
                c.GpuBucketScene = null;
                c.GpuBucket = -1;
            }
    }

    /// <summary>Scatter (dirty records → persistent buffers) and cull (records → compacted per-bucket instance lists +
    /// DrawIndexedIndirect instance counts). The plane test is <see cref="Frustum.Intersects"/>'s, on the same planes and the
    /// same centre / extents values.</summary>
    private const string Wgsl = @"
struct Cull {
  cam: array<vec4<f32>, 6>,
  light: array<vec4<f32>, 6>,
  count: u32, buckets: u32, mode: u32, shadowMode: u32,
  cap: u32, check: u32, patches: u32, cascades: u32,
  casc: array<vec4<f32>, 24>,
};
@group(0) @binding(0) var<uniform> cu: Cull;
@group(0) @binding(1) var<storage, read_write> src: array<f32>;
@group(0) @binding(2) var<storage, read_write> objs: array<vec4<f32>>;
@group(0) @binding(3) var<storage, read_write> args: array<atomic<u32>>;
@group(0) @binding(4) var<storage, read_write> dst: array<f32>;
@group(0) @binding(5) var<storage, read_write> vis: array<u32>;
@group(0) @binding(6) var<storage, read> pat: array<f32>;

@compute @workgroup_size(64) fn scatter(@builtin(global_invocation_id) id: vec3<u32>) {
  let p = id.x;
  if (p >= cu.patches) { return; }
  let b = p * 40u;
  let slot = bitcast<u32>(pat[b]);
  for (var j = 0u; j < 25u; j = j + 1u) { src[slot * 25u + j] = pat[b + 4u + j]; }
  objs[slot * 2u] = vec4<f32>(pat[b + 29u], pat[b + 30u], pat[b + 31u], pat[b + 32u]);
  objs[slot * 2u + 1u] = vec4<f32>(pat[b + 33u], pat[b + 34u], pat[b + 35u], pat[b + 36u]);
}

fn outside(p: vec4<f32>, c: vec3<f32>, e: vec3<f32>) -> bool {
  let d = p.x * c.x + p.y * c.y + p.z * c.z + p.w;
  let r = abs(p.x) * e.x + abs(p.y) * e.y + abs(p.z) * e.z;
  return d + r < 0.0;
}

fn emit(o: u32, bucket: u32, i: u32) {
  let a = (o * cu.buckets + bucket) * 5u;
  let k = atomicAdd(&args[a + 1u], 1u);
  let d = (atomicLoad(&args[a + 4u]) + k) * 25u;
  let s = i * 25u;
  for (var j = 0u; j < 25u; j = j + 1u) { dst[d + j] = src[s + j]; }
}

@compute @workgroup_size(64) fn cull(@builtin(global_invocation_id) id: vec3<u32>) {
  let i = id.x;
  if (i >= cu.count) { return; }
  let c4 = objs[i * 2u];
  let e4 = objs[i * 2u + 1u];
  let flags = bitcast<u32>(c4.w);
  var v = 0u;
  if ((flags & 1u) != 0u) {
    let bucket = bitcast<u32>(e4.w);
    let c = c4.xyz;
    let e = e4.xyz;
    let noCull = (cu.mode & 1u) == 0u || (flags & 8u) != 0u;
    var inCam = true;
    var inLight = true;
    if (!noCull) {
      for (var k = 0u; k < 6u; k = k + 1u) { if (outside(cu.cam[k], c, e)) { inCam = false; } }
      for (var k = 0u; k < 6u; k = k + 1u) { if (outside(cu.light[k], c, e)) { inLight = false; } }
    }
    if (inCam) { emit(0u, bucket, i); v = v | 1u; }
    if ((cu.mode & 2u) != 0u && (flags & 2u) != 0u && inLight) {
      v = v | 2u;
      let st = (flags & 4u) != 0u;
      if (cu.shadowMode == 0u || !st) { emit(1u, bucket, i); }
      else if (cu.shadowMode == 2u) { emit(2u, bucket, i); }
    }
    // [shadows] sun cascades: every caster inside cascade c's box goes to output 1 + c
    if (cu.cascades > 0u && (flags & 2u) != 0u) {
      for (var cc = 0u; cc < cu.cascades; cc = cc + 1u) {
        var inC = true;
        if (!noCull) { for (var k = 0u; k < 6u; k = k + 1u) { if (outside(cu.casc[cc * 6u + k], c, e)) { inC = false; } } }
        if (inC) { emit(1u + cc, bucket, i); v = v | 2u; }
      }
    }
  }
  if (cu.check != 0u) { vis[i] = v; }
}
";
}

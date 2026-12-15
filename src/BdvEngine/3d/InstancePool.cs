using System.Numerics;
using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace BdvEngine;

// [wyrdmark-gpuinst] GPU-driven instancing for vegetation-scale instance sets (docs/native/gpuinst.md).

/// <summary>One mesh + material drawn for an <see cref="InstanceLod"/> (a tree's LOD has a bark part and a leaf part).</summary>
/// <summary>[wyrdmark-flora] The order of a material group's draw entries (<see cref="InstancePool.DrawOrder"/>).</summary>
public enum InstanceDrawOrder
{
    NearFirst, Prototype
}

public sealed class InstancePart
{
    public Mesh Mesh;
    public Material Material;
    /// <summary>This part casts into shadow views (also needs its level's <see cref="InstanceLod.CastShadows"/> and the
    /// material's <see cref="Material.CastShadows"/>).</summary>
    public bool CastShadows = true;
    public InstancePart(Mesh mesh, Material material)
    {
        Mesh = mesh;
        Material = material;
    }
}

/// <summary>One distance level of an <see cref="InstancePrototype"/>: drawn while the instance is nearer than
/// <see cref="Within"/> (and farther than the previous level's), crossfading over the prototype's <see cref="InstancePrototype.Band"/>.</summary>
public sealed class InstanceLod
{
    /// <summary>Far edge of this level (m; × <see cref="InstancePool.LodScale"/>, × the instance's scale with
    /// <see cref="InstancePrototype.ScaleDistances"/>). The last level's is the draw distance.</summary>
    public float Within;
    /// <summary>The level casts into shadow views (a camera-facing impostor usually does not).</summary>
    public bool CastShadows = true;
    /// <summary>Engine crossfade in the band: a 4×4 ordered dither, outgoing and incoming levels keep complementary pixels.
    /// Off = the level pops (or a hook fades it itself: <c>i_lod</c> in the vertex stage, <c>bdvLodKeep(key)</c> in the
    /// fragment stage). A solid material with dither on draws with a discarding program.</summary>
    public bool Dither = true;
    public readonly List<InstancePart> Parts = new();
    public InstanceLod(float within)
    {
        Within = within;
    }
    public InstanceLod Add(Mesh mesh, Material material, bool castShadows = true)
    {
        Parts.Add(new InstancePart(mesh, material) { CastShadows = castShadows });
        return this;
    }
}

/// <summary>A kind of instance (a tree species and variant, a bush, a rock): its LOD chain and local bounds.</summary>
public sealed class InstancePrototype
{
    public string Name;
    public readonly List<InstanceLod> Levels = new();
    /// <summary>Crossfade half-width (m) at every level boundary and at the draw distance (0 = levels pop).</summary>
    public float Band;
    /// <summary>Distances are per unit of the instance's scale (<see cref="LodComponent"/>'s rule): a tree scaled 2× keeps its
    /// detail twice as far.</summary>
    public bool ScaleDistances;
    /// <summary>Local bounds of one instance (culling, shadow size rules). Null = the union of the level meshes' bounds.</summary>
    public Bounds? LocalBounds;
    public InstancePrototype(string name)
    {
        Name = name;
    }
    /// <summary>Add a level (fluent): <c>proto.Lod(30, (bark0, barkMat), (leaf0, leafMat))</c>.</summary>
    public InstancePrototype Lod(float within, params (Mesh Mesh, Material Material)[] parts)
    {
        var l = new InstanceLod(within);
        foreach (var (m, mt) in parts)
            l.Add(m, mt);
        Levels.Add(l);
        return this;
    }
    /// <summary>The local bounds of one instance: <see cref="LocalBounds"/> or the union of the level meshes' bounds.</summary>
    public Bounds GetBounds()
    {
        if (LocalBounds is { } b)
            return b;
        bool any = false;
        var lo = new Vector3(float.MaxValue);
        var hi = new Vector3(float.MinValue);
        foreach (var l in Levels)
        foreach (var p in l.Parts)
        {
            lo = Vector3.Min(lo, p.Mesh.BoundsMin);
            hi = Vector3.Max(hi, p.Mesh.BoundsMax);
            any = true;
        }
        return any ? new Bounds(lo, hi) : new Bounds(Vector3.Zero, Vector3.Zero);
    }
}

/// <summary>Which instances a shadow view draws (per sun cascade, the sun box and local lights): data, evaluated per instance on
/// the GPU. Instances whose camera level is beyond the draw distance never cast.</summary>
public struct InstanceShadowRule
{
    /// <summary>Cast with at least this level (coarser geometry in coarse cascades; clamped to the prototype's last level).</summary>
    public int MinLod;
    /// <summary>Instances smaller than this (bounding radius × scale, m) don't cast (below the cascade's texel size).</summary>
    public float MinSize;
    /// <summary>Instances nearer to / farther from the camera than these don't cast (a near caster's shadow can't reach the
    /// far cascade's receivers; a far one can't reach the near cascade's).</summary>
    public float MinDistance, MaxDistance;
    /// <summary>The rule that draws everything.</summary>
    public static InstanceShadowRule All => new() { MaxDistance = float.PositiveInfinity };
    public InstanceShadowRule(int minLod = 0, float minSize = 0f, float minDistance = 0f, float maxDistance = float.PositiveInfinity)
    {
        MinLod = minLod;
        MinSize = minSize;
        MinDistance = minDistance;
        MaxDistance = maxDistance;
    }
}

/// <summary>A chunk of a pool's instances (one streamed zone's trees): added and removed as a unit.</summary>
public readonly record struct InstanceChunk(int Slot, int Generation)
{
    public bool IsValid => Generation > 0;
    public static readonly InstanceChunk None = new(-1, 0);
}

/// <summary>Counters of one <see cref="InstancePool"/>.</summary>
/// <summary>[wyrdmark-editor] One live chunk of an <see cref="InstancePool"/> as tools see it (<see cref="InstancePool.TryGetChunkInfo"/>).</summary>
public readonly record struct InstanceChunkInfo(InstanceChunk Chunk, int Count, Vector3 WorldMin, Vector3 WorldMax, object? Key, int Prototypes);

public sealed class InstancePoolStats
{
    public int Instances, Chunks, Pages, Groups, Entries, Lists;
    /// <summary>Last render: views culled, entries capacity reserved (CPU bounds), draws issued (MDI count as one).</summary>
    public int Views, Capacity, Draws, ShadowDraws;
    /// <summary>Last render on the CPU path: entries emitted (camera, shadow views).</summary>
    public int CameraEntries, ShadowEntries;
    /// <summary>True when the last render culled on the GPU (WebGPU compute), false = the CPU path.</summary>
    public bool Gpu;
    /// <summary>CPU milliseconds of the last render's pool preparation (planning + uploads + recording / CPU cull).</summary>
    public double PrepareMs;
}

/// <summary>
/// [wyrdmark-gpuinst] GPU-driven instances: a persistent, chunk-addressable set of instances of several
/// <see cref="InstancePrototype"/>s (each with N LOD levels of one or more mesh parts), culled per instance on the GPU for EVERY
/// view the renderer draws — the camera, each sun cascade (or the sun box), spot lights and every point-light cube face — with
/// distance LOD selection, crossfade bands, per-cascade caster rules and per-instance hide bits, compacted into indirect
/// arguments and drawn with one <c>MultiDrawIndexedIndirect</c> per material group and view. A forest of 100 000 trees of 20
/// species × 4 levels is a handful of draws in every pass and no per-frame CPU work per instance.
/// <code>
/// var pool = new InstancePool("forest", data: ("aTree", 4));          // per-instance data a hook reads by name
/// int oak = pool.AddPrototype(new InstancePrototype("oak") { Band = 3 }
///     .Lod(30, (oakBark0, bark), (oakLeaf0, leaf))
///     .Lod(120, (oakBark1, bark), (oakLeaf1, leaf))
///     .Lod(1300, (impostorQuad, impostorMat)));
/// pool.Prototypes[oak].Levels[2].CastShadows = false;
/// var zone = pool.AddChunk(matrices, protos, data);                  // a streamed zone; RemoveChunk(zone) when it leaves
/// pool.SetHidden(zone, 17, true);                                     // a felled tree: no rebuild
/// pool.CascadeRules[2] = new InstanceShadowRule(minLod: 1, minSize: 1.5f, minDistance: 130);
/// node.AddComponent(pool);
/// </code>
/// <para>Instances are in WORLD space (the owner node's transform is not applied). Materials keep everything they do
/// elsewhere: surface hooks (wind in the Vertex hook runs in every shadow pass too), translucency, alpha-to-coverage cut-outs.
/// Hooks read the pool's data attributes under their names (declare them in <see cref="SurfaceHook.Attributes"/>), the
/// instance colour as <c>i_color</c> and the LOD crossfade as <c>i_lod</c> (vertex) / <c>bdvLodKeep(key)</c> (fragment);
/// <c>GPU_INSTANCES</c> is defined in these programs.</para>
/// <para>WebGPU: culling, LOD and compaction run in a compute pass per frame (records are never re-uploaded unless they
/// change). OpenGL 4.1 (no compute): the same selection runs on the CPU in parallel (<see cref="Jobs"/>) and only the
/// compacted 4-byte entries are uploaded — the same shaders draw both.</para>
/// </summary>
public sealed class InstancePool : BaseComponent
{
    /// <summary>Slots per page (a multiple of 32: whole hide-bit words). Small, so a streamed zone of ~60–100 instances
    /// wastes little; a chunk owns as many pages as it needs.</summary>
    public const int PageSize = 64;
    public const int MaxLevels = 8;
    /// <summary>Most views (camera + sun cascades/box + spots + point faces) one render culls for.</summary>
    public const int MaxViews = 64;

    // ── configuration ──
    /// <summary>Multiplies every distance (a quality setting).</summary>
    public float LodScale = 1f;
    /// <summary>[wyrdmark-flora] Draw order inside a material group's multi-draw: <see cref="InstanceDrawOrder.NearFirst"/> (the
    /// default) = level-major — every prototype's LOD 0 entries, then LOD 1 … (levels are distance bands, so nearer instances
    /// draw first and early depth testing rejects the hidden fragments of farther ones: alpha-tested foliage and grass, whose
    /// discard defeats hidden-surface removal, shade far fewer fragments); <see cref="InstanceDrawOrder.Prototype"/> =
    /// prototype-major (the old order). Change before the first frame (it re-merges the groups).</summary>
    public InstanceDrawOrder DrawOrder
    {
        get => _drawOrder; set
        {
            if (_drawOrder != value)
            {
                _drawOrder = value;
                _layoutDirty = true;
            }
        }
    }
    private InstanceDrawOrder _drawOrder = Environment.GetEnvironmentVariable("BDV_GPUINST_ORDER") == "proto" ? InstanceDrawOrder.Prototype : InstanceDrawOrder.NearFirst;
    /// <summary>Per sun cascade (index = cascade): which instances cast into it. Default: everything.</summary>
    public readonly InstanceShadowRule[] CascadeRules = { InstanceShadowRule.All, InstanceShadowRule.All, InstanceShadowRule.All, InstanceShadowRule.All };
    /// <summary>The single sun box map (no cascades).</summary>
    public InstanceShadowRule SunRule = InstanceShadowRule.All;
    /// <summary>Spot lights and point-light cube faces.</summary>
    public InstanceShadowRule LocalLightRule = InstanceShadowRule.All;
    /// <summary>Cast into spot / point-light shadows at all.</summary>
    public bool LocalLightShadows = true;
    /// <summary>Draw / cast at all (cheap toggle: nothing is culled or drawn).</summary>
    public bool Visible = true;
    public readonly InstancePoolStats Stats = new();
    /// <summary>Instance colours stored (<c>i_color</c>); else white.</summary>
    public bool HasColors
    {
        get;
    }

    // ── prototypes and geometry ──
    private readonly List<InstancePrototype> _protos = new();
    public IReadOnlyList<InstancePrototype> Prototypes => _protos;
    private readonly (string Name, int Size)[] _data;
    internal readonly GpuInstLayout Layout;
    /// <summary>Floats of data per instance (the declared attributes' sizes, packed) as <see cref="AddChunk"/> takes them.</summary>
    public int DataFloats
    {
        get;
    }
    internal int Stride => Layout.Stride;
    private bool _layoutDirty = true;
    internal int LayoutVersion;

    internal sealed class DrawGroup
    {
        public Material Mat = null!;
        public bool Dither;
        public Mesh Merged = null!;
        public int FirstEntry, EntryCount;
        public bool Casts;
        public int Proto0;   // (diagnostics)
    }
    internal struct DrawEntry
    {
        public int Proto, Level, Part, Group, FirstIndex, IndexCount, ListLocal;
        public bool Casts;
    }
    internal readonly List<DrawGroup> Groups = new();
    internal DrawEntry[] Entries = Array.Empty<DrawEntry>();
    /// <summary>Lists per view (Σ levels of every prototype) and each prototype's first list.</summary>
    internal int ListsPerView;
    internal int[] ProtoListOffset = Array.Empty<int>();
    /// <summary>Per prototype, the GPU/CPU cull record (<see cref="ProtoWords"/> u32 each).</summary>
    internal const int ProtoWords = 32;
    internal uint[] ProtoMeta = Array.Empty<uint>();
    private float[] _protoRadius = Array.Empty<float>();
    private uint[] _protoCastMask = Array.Empty<uint>();
    private Bounds[] _protoBounds = Array.Empty<Bounds>();
    private float _maxReach;   // the farthest level edge + band of any prototype (before LodScale / instance scale)

    // ── storage: paged records, chunks, hide bits ──
    internal float[] Rec = Array.Empty<float>();   // CPU mirror: Slots × Stride × 4 floats
    private int[] _pageChunk = Array.Empty<int>();
    private readonly Stack<int> _freePages = new();
    private int _pageHigh;
    internal int Slots => _pageHigh * PageSize;
    internal uint[] Hidden = Array.Empty<uint>();
    private struct ChunkRec
    {
        public int[] Pages; public int Count, Gen; public bool Alive;
        public Vector3 WMin, WMax, OMin, OMax; public float SMin, SMax;
        public int[] HistProto, HistCount;
        public object? Key;
    }
    private ChunkRec[] _chunks = new ChunkRec[64];
    private readonly Stack<int> _freeChunks = new();
    private int _chunkHigh;
    internal uint[] ChunkTable = new uint[64];
    private int _liveInstances, _liveChunks;
    // dirty state for the GPU copies
    private readonly List<int> _dirtyPages = new();
    private bool[] _pageDirty = Array.Empty<bool>();
    internal int HiddenDirtyLo = int.MaxValue, HiddenDirtyHi = -1, ChunkDirtyLo = int.MaxValue, ChunkDirtyHi = -1;
    internal int StorageVersion;   // bumped when the record / bit arrays were reallocated

    /// <summary>[wyrdmark-gpuprof] The name given at creation (labels, timelines).</summary>
    public readonly string PoolName;
    public InstancePool(string name = "instances", bool colors = false, params (string Name, int Floats)[] data) : base(new PoolData(name))
    {
        PoolName = name;
        HasColors = colors;
        _data = data;
        int f = 0;
        foreach (var (n, s) in data)
        {
            if (s < 1 || s > 4)
                throw new ArgumentOutOfRangeException(nameof(data), $"InstancePool '{name}': data attribute '{n}' must have 1–4 floats");
            f += s;
        }
        DataFloats = f;
        Layout = new GpuInstLayout(colors, data);
    }

    /// <summary>Register a prototype; returns its index (the value <see cref="AddChunk"/> takes per instance).</summary>
    public int AddPrototype(InstancePrototype p)
    {
        if (p.Levels.Count == 0 || p.Levels.Count > MaxLevels)
            throw new ArgumentException($"InstancePrototype '{p.Name}': 1–{MaxLevels} levels");
        for (int l = 0; l < p.Levels.Count; l++)
        {
            if (p.Levels[l].Parts.Count == 0)
                throw new ArgumentException($"InstancePrototype '{p.Name}': level {l} has no parts");
            if (l > 0 && p.Levels[l].Within <= p.Levels[l - 1].Within)
                throw new ArgumentException($"InstancePrototype '{p.Name}': level distances must increase");
            foreach (var part in p.Levels[l].Parts)
            {
                var m = part.Mesh;
                if (m.IsSkinned || m.Primitive != PrimitiveType.Triangles || m.InstanceCount >= 0)
                    throw new ArgumentException($"InstancePrototype '{p.Name}': level {l} mesh must be plain triangles (not skinned / instanced geometry)");
                if (part.Material.IsTransparent)
                    throw new ArgumentException($"InstancePrototype '{p.Name}': transparent materials are not supported (opaque / cutout only)");
            }
        }
        _protos.Add(p);
        _layoutDirty = true;
        return _protos.Count - 1;
    }

    /// <summary>Re-read the prototypes' settings (distances, band, flags, parts) after editing them.</summary>
    public void PrototypesChanged() => _layoutDirty = true;

    /// <summary>Show / hide every instance of a prototype (WYRDMARK's <c>setReveal</c>: ore veins only seen with an item) —
    /// one flag, nothing re-uploaded but the prototype table.</summary>
    public void SetPrototypeVisible(int prototype, bool visible)
    {
        EnsureLayout();
        int o = prototype * ProtoWords + 7;
        uint f = visible ? ProtoMeta[o] & ~2u : ProtoMeta[o] | 2u;
        if (f == ProtoMeta[o])
            return;
        ProtoMeta[o] = f;
        MetaVersion++;
    }
    public bool IsPrototypeVisible(int prototype)
    {
        EnsureLayout();
        return (ProtoMeta[prototype * ProtoWords + 7] & 2u) == 0;
    }
    /// <summary>Bumped when the prototype table changed without a layout change (visibility).</summary>
    internal int MetaVersion;

    // ── chunks ──

    /// <summary>Add a chunk of <paramref name="transforms"/>.Length instances (affine world matrices; <paramref name="prototypes"/>
    /// one index each; <paramref name="data"/> <see cref="DataFloats"/> floats each; <paramref name="colors"/> one each when the
    /// pool has colours). Uploads only this chunk's pages.</summary>
    public InstanceChunk AddChunk(ReadOnlySpan<Matrix4x4> transforms, ReadOnlySpan<int> prototypes, ReadOnlySpan<float> data = default, ReadOnlySpan<Vector4> colors = default, object? key = null)
    {
        int n = transforms.Length;
        if (prototypes.Length != n)
            throw new ArgumentException("AddChunk: one prototype per transform");
        if (DataFloats > 0 && data.Length != n * DataFloats)
            throw new ArgumentException($"AddChunk: {DataFloats} data floats per instance expected");
        if (HasColors && colors.Length != 0 && colors.Length != n)
            throw new ArgumentException("AddChunk: one colour per instance");
        EnsureLayout();
        int cs = _freeChunks.Count > 0 ? _freeChunks.Pop() : _chunkHigh++;
        if (cs >= _chunks.Length)
        {
            Array.Resize(ref _chunks, _chunks.Length * 2);
            Array.Resize(ref ChunkTable, _chunks.Length);
            StorageVersion++;
        }
        ref var c = ref _chunks[cs];
        int gen = c.Gen + 1;
        if (gen >= 0x7FFFFFFF)
            gen = 1;
        int pages = (n + PageSize - 1) / PageSize;
        c = new ChunkRec
        {
            Pages = new int[pages],
            Count = n,
            Gen = gen,
            Alive = true,
            Key = key,
            SMin = float.MaxValue,
            SMax = 0f,
            WMin = new Vector3(float.MaxValue),
            WMax = new Vector3(float.MinValue),
            OMin = new Vector3(float.MaxValue),
            OMax = new Vector3(float.MinValue)
        };
        for (int p = 0; p < pages; p++)
            c.Pages[p] = AllocPage(cs);
        var hist = new Dictionary<int, int>();
        int stride = Stride, rf = stride * 4;
        for (int i = 0; i < n; i++)
        {
            int proto = prototypes[i];
            if ((uint)proto >= (uint)_protos.Count)
                throw new ArgumentOutOfRangeException(nameof(prototypes), $"AddChunk: prototype {proto} is not registered");
            ref readonly var m = ref transforms[i];
            if (m.M14 != 0f || m.M24 != 0f || m.M34 != 0f || m.M44 != 1f)
                throw new ArgumentException("AddChunk: instance transforms must be affine");
            int slot = c.Pages[i / PageSize] * PageSize + i % PageSize;
            WriteRecord(slot, m, proto, cs, gen, data.IsEmpty ? default : data.Slice(i * DataFloats, DataFloats), HasColors && !colors.IsEmpty ? colors[i] : Vector4.One);
            hist[proto] = hist.GetValueOrDefault(proto) + 1;
            Grow(ref c, slot, proto);
        }
        // the tail of the last page: dead slots
        for (int i = n; i < pages * PageSize; i++)
            MarkDead(c.Pages[i / PageSize] * PageSize + i % PageSize);
        c.HistProto = new int[hist.Count];
        c.HistCount = new int[hist.Count];
        int h = 0;
        foreach (var (k, v) in hist)
        {
            c.HistProto[h] = k;
            c.HistCount[h] = v;
            h++;
        }
        for (int p = 0; p < pages; p++)
        {
            int pg = c.Pages[p];
            for (int w = 0; w < PageSize / 32; w++)
                Hidden[pg * (PageSize / 32) + w] = 0;
            MarkHiddenDirty(pg * (PageSize / 32), PageSize / 32);
        }
        ChunkTable[cs] = ((uint)gen << 1) | 1u;
        MarkChunkDirty(cs);
        _liveInstances += n;
        _liveChunks++;
        return new InstanceChunk(cs, gen);
    }

    /// <summary>Remove a chunk (its pages are reused; nothing else is re-uploaded).</summary>
    public void RemoveChunk(InstanceChunk chunk)
    {
        if (!Valid(chunk))
            return;
        ref var c = ref _chunks[chunk.Slot];
        c.Alive = false;
        foreach (var pg in c.Pages)
        {
            _pageChunk[pg] = -1;
            _freePages.Push(pg);
        }
        _liveInstances -= c.Count;
        _liveChunks--;
        c.Pages = Array.Empty<int>();
        c.Count = 0;
        c.Key = null;
        c.HistProto = c.HistCount = Array.Empty<int>();
        ChunkTable[chunk.Slot] = 0;
        MarkChunkDirty(chunk.Slot);
        _freeChunks.Push(chunk.Slot);
    }

    /// <summary>Remove every chunk.</summary>
    public void Clear()
    {
        for (int s = 0; s < _chunkHigh; s++)
        if (_chunks[s].Alive)
            RemoveChunk(new InstanceChunk(s, _chunks[s].Gen));
    }

    /// <summary>The chunk is live (added and not removed since).</summary>
    public bool Valid(InstanceChunk c) => c.Slot >= 0 && c.Slot < _chunkHigh && _chunks[c.Slot].Alive && _chunks[c.Slot].Gen == c.Generation;
    public int CountOf(InstanceChunk c) => Valid(c) ? _chunks[c.Slot].Count : 0;
    public object? KeyOf(InstanceChunk c) => Valid(c) ? _chunks[c.Slot].Key : null;
    public int InstanceCount => _liveInstances;
    public int ChunkCount => _liveChunks;

    /// <summary>[wyrdmark-editor] Chunk slots used so far: <see cref="TryGetChunkInfo"/> for each of 0..ChunkSlotCount−1 lists the
    /// live chunks (tools: the editor's Instancing panel and overlay). Main thread.</summary>
    public int ChunkSlotCount => _chunkHigh;
    /// <summary>[wyrdmark-editor] The live chunk in <paramref name="slot"/>: its handle, instance count, world box of its
    /// instances' bounds, distance-origin box and key. False for a free slot.</summary>
    public bool TryGetChunkInfo(int slot, out InstanceChunkInfo info)
    {
        if ((uint)slot >= (uint)_chunkHigh || !_chunks[slot].Alive)
        {
            info = default;
            return false;
        }
        ref readonly var c = ref _chunks[slot];
        info = new InstanceChunkInfo(new InstanceChunk(slot, c.Gen), c.Count, c.WMin, c.WMax, c.Key, c.HistProto?.Length ?? 0);
        return true;
    }
    /// <summary>[wyrdmark-editor] How many instances of each prototype a live chunk holds (prototype index → count).</summary>
    public int ChunkPrototypes(InstanceChunk chunk, Span<(int Prototype, int Count)> into)
    {
        if (!Valid(chunk))
            return 0;
        ref readonly var c = ref _chunks[chunk.Slot];
        int n = Math.Min(into.Length, c.HistProto?.Length ?? 0);
        for (int i = 0; i < n; i++)
            into[i] = (c.HistProto![i], c.HistCount[i]);
        return n;
    }

    /// <summary>Hide / show one instance (a felled tree, a picked plant): one bit, no rebuild.</summary>
    public void SetHidden(InstanceChunk chunk, int index, bool hidden)
    {
        int s = SlotOf(chunk, index);
        uint bit = 1u << (s & 31);
        int w = s >> 5;
        uint v = hidden ? Hidden[w] | bit : Hidden[w] & ~bit;
        if (v == Hidden[w])
            return;
        Hidden[w] = v;
        MarkHiddenDirty(w, 1);
    }
    public bool IsHidden(InstanceChunk chunk, int index)
    {
        int s = SlotOf(chunk, index);
        return (Hidden[s >> 5] & (1u << (s & 31))) != 0;
    }

    /// <summary>Move one instance (its record is re-uploaded; the chunk's bounds only grow).</summary>
    public void SetTransform(InstanceChunk chunk, int index, in Matrix4x4 m)
    {
        if (m.M14 != 0f || m.M24 != 0f || m.M34 != 0f || m.M44 != 1f)
            throw new ArgumentException("SetTransform: instance transforms must be affine");
        int s = SlotOf(chunk, index);
        var r = Rec.AsSpan(s * Stride * 4);
        r[0] = m.M11;
        r[1] = m.M12;
        r[2] = m.M13;
        r[3] = m.M41;
        r[4] = m.M21;
        r[5] = m.M22;
        r[6] = m.M23;
        r[7] = m.M42;
        r[8] = m.M31;
        r[9] = m.M32;
        r[10] = m.M33;
        r[11] = m.M43;
        Grow(ref _chunks[chunk.Slot], s, (int)BitConverter.SingleToUInt32Bits(r[12]));
        MarkRecordDirty(s);
    }

    /// <summary>Set data attribute <paramref name="attribute"/> (declaration order) of one instance.</summary>
    public void SetData(InstanceChunk chunk, int index, int attribute, Vector4 value)
    {
        int s = SlotOf(chunk, index);
        int o = (s * Stride + Layout.Data[attribute].Texel) * 4;
        Rec[o] = value.X;
        Rec[o + 1] = value.Y;
        Rec[o + 2] = value.Z;
        Rec[o + 3] = value.W;
        MarkRecordDirty(s);
    }
    public void SetColor(InstanceChunk chunk, int index, Vector4 rgba)
    {
        if (!HasColors)
            throw new InvalidOperationException("InstancePool: created without colours");
        int s = SlotOf(chunk, index);
        int o = (s * Stride + 4) * 4;
        Rec[o] = rgba.X;
        Rec[o + 1] = rgba.Y;
        Rec[o + 2] = rgba.Z;
        Rec[o + 3] = rgba.W;
        MarkRecordDirty(s);
    }
    public Matrix4x4 GetTransform(InstanceChunk chunk, int index)
    {
        int s = SlotOf(chunk, index);
        var r = Rec.AsSpan(s * Stride * 4);
        return new Matrix4x4(r[0], r[1], r[2], 0, r[4], r[5], r[6], 0, r[8], r[9], r[10], 0, r[3], r[7], r[11], 1);
    }

    private int SlotOf(InstanceChunk chunk, int index)
    {
        if (!Valid(chunk))
            throw new ArgumentException("InstancePool: invalid chunk");
        ref var c = ref _chunks[chunk.Slot];
        if ((uint)index >= (uint)c.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        return c.Pages[index / PageSize] * PageSize + index % PageSize;
    }

    private int AllocPage(int chunkSlot)
    {
        int pg;
        if (_freePages.Count > 0)
            pg = _freePages.Pop();
        else
        {
            pg = _pageHigh++;
            if (pg >= _pageChunk.Length)
            {
                int cap = Math.Max(16, _pageChunk.Length * 2);
                Array.Resize(ref _pageChunk, cap);
                Array.Resize(ref _pageDirty, cap);
                Array.Resize(ref Rec, cap * PageSize * Stride * 4);
                Array.Resize(ref Hidden, cap * PageSize / 32);
                StorageVersion++;
            }
        }
        _pageChunk[pg] = chunkSlot;
        MarkPageDirty(pg);
        return pg;
    }

    private void WriteRecord(int slot, in Matrix4x4 m, int proto, int chunk, int gen, ReadOnlySpan<float> data, Vector4 color)
    {
        var r = Rec.AsSpan(slot * Stride * 4, Stride * 4);
        r[0] = m.M11;
        r[1] = m.M12;
        r[2] = m.M13;
        r[3] = m.M41;
        r[4] = m.M21;
        r[5] = m.M22;
        r[6] = m.M23;
        r[7] = m.M42;
        r[8] = m.M31;
        r[9] = m.M32;
        r[10] = m.M33;
        r[11] = m.M43;
        r[12] = BitConverter.UInt32BitsToSingle((uint)proto);
        r[13] = BitConverter.UInt32BitsToSingle((uint)chunk);
        r[14] = BitConverter.UInt32BitsToSingle((uint)gen);
        r[15] = 0f;
        int t = 16;
        if (HasColors)
        {
            r[16] = color.X;
            r[17] = color.Y;
            r[18] = color.Z;
            r[19] = color.W;
            t = 20;
        }
        int f = 0;
        foreach (var (_, size) in _data)
        {
            for (int k = 0; k < 4; k++)
                r[t + k] = k < size && !data.IsEmpty ? data[f + k] : 0f;
            f += size;
            t += 4;
        }
    }

    private void MarkDead(int slot)
    {
        var r = Rec.AsSpan(slot * Stride * 4, Stride * 4);
        r.Clear();
        r[12] = BitConverter.UInt32BitsToSingle(0xFFFFFFFFu);
    }

    private void Grow(ref ChunkRec c, int slot, int proto)
    {
        var r = Rec.AsSpan(slot * Stride * 4);
        var b = WorldBounds(r, proto);
        c.WMin = Vector3.Min(c.WMin, b.Min);
        c.WMax = Vector3.Max(c.WMax, b.Max);
        var o = new Vector3(r[3], r[7], r[11]);
        c.OMin = Vector3.Min(c.OMin, o);
        c.OMax = Vector3.Max(c.OMax, o);
        float s0 = MathF.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]);
        float sm = MathF.Max(s0, MathF.Max(MathF.Sqrt(r[4] * r[4] + r[5] * r[5] + r[6] * r[6]), MathF.Sqrt(r[8] * r[8] + r[9] * r[9] + r[10] * r[10])));
        c.SMin = MathF.Min(c.SMin, s0);
        c.SMax = MathF.Max(c.SMax, MathF.Max(s0, sm));
    }

    private Bounds WorldBounds(ReadOnlySpan<float> r, int proto)
    {
        var lb = _protoBounds[proto];
        var lc = lb.Center;
        var le = lb.Extents;
        var cc = new Vector3(lc.X * r[0] + lc.Y * r[4] + lc.Z * r[8] + r[3], lc.X * r[1] + lc.Y * r[5] + lc.Z * r[9] + r[7], lc.X * r[2] + lc.Y * r[6] + lc.Z * r[10] + r[11]);
        var e = new Vector3(MathF.Abs(r[0]) * le.X + MathF.Abs(r[4]) * le.Y + MathF.Abs(r[8]) * le.Z,
                            MathF.Abs(r[1]) * le.X + MathF.Abs(r[5]) * le.Y + MathF.Abs(r[9]) * le.Z,
                            MathF.Abs(r[2]) * le.X + MathF.Abs(r[6]) * le.Y + MathF.Abs(r[10]) * le.Z);
        return Bounds.FromCenterExtents(cc, e);
    }

    private void MarkPageDirty(int pg)
    {
        if (_pageDirty[pg])
            return;
        _pageDirty[pg] = true;
        _dirtyPages.Add(pg);
    }
    // single-record edits (a wobbling tree, a recoloured plant): uploaded record by record unless their page goes up whole
    private readonly List<int> _dirtySlots = new();
    private void MarkRecordDirty(int slot)
    {
        if (!_pageDirty[slot / PageSize])
            _dirtySlots.Add(slot);
    }
    private void MarkHiddenDirty(int w, int n)
    {
        HiddenDirtyLo = Math.Min(HiddenDirtyLo, w);
        HiddenDirtyHi = Math.Max(HiddenDirtyHi, w + n);
    }
    private void MarkChunkDirty(int cs)
    {
        ChunkDirtyLo = Math.Min(ChunkDirtyLo, cs);
        ChunkDirtyHi = Math.Max(ChunkDirtyHi, cs + 1);
    }
    internal int ChunkSlots => _chunkHigh;

    // ── layout: prototype records, draw groups (merged geometry per material), entries ──

    internal void EnsureLayout()
    {
        if (!_layoutDirty)
            return;
        _layoutDirty = false;
        LayoutVersion++;
        int np = _protos.Count;
        bool[]? hiddenProtos = null;
        if (ProtoMeta.Length >= ProtoWords)
        {
            hiddenProtos = new bool[ProtoMeta.Length / ProtoWords];
            for (int q = 0; q < hiddenProtos.Length; q++)
                hiddenProtos[q] = (ProtoMeta[q * ProtoWords + 7] & 2u) != 0;
        }
        ProtoListOffset = new int[np];
        ProtoMeta = new uint[Math.Max(1, np) * ProtoWords];
        _protoRadius = new float[np];
        _protoCastMask = new uint[np];
        _protoBounds = new Bounds[np];
        int lists = 0;
        for (int p = 0; p < np; p++)
        {
            var pr = _protos[p];
            ProtoListOffset[p] = lists;
            lists += pr.Levels.Count;
            var b = pr.GetBounds();
            _protoBounds[p] = b;
            var c = b.Center;
            var e = b.Extents;
            int o = p * ProtoWords;
            ProtoMeta[o] = F(c.X);
            ProtoMeta[o + 1] = F(c.Y);
            ProtoMeta[o + 2] = F(c.Z);
            float rad = e.Length();
            _protoRadius[p] = rad;
            ProtoMeta[o + 3] = F(rad);
            ProtoMeta[o + 4] = F(e.X);
            ProtoMeta[o + 5] = F(e.Y);
            ProtoMeta[o + 6] = F(e.Z);
            ProtoMeta[o + 7] = (pr.ScaleDistances ? 1u : 0u) | (hiddenProtos != null && p < hiddenProtos.Length && hiddenProtos[p] ? 2u : 0u);
            ProtoMeta[o + 8] = (uint)pr.Levels.Count;
            // the band never reaches past the middle of a level (bands of neighbouring boundaries don't overlap)
            float band = MathF.Max(0f, pr.Band);
            for (int l = 0; l < pr.Levels.Count; l++)
            {
                float lo = l == 0 ? 0f : pr.Levels[l - 1].Within;
                band = MathF.Min(band, (pr.Levels[l].Within - lo) * 0.5f);
            }
            ProtoMeta[o + 9] = F(band);
            uint cast = 0;
            for (int l = 0; l < pr.Levels.Count; l++)
            {
                var lv = pr.Levels[l];
                bool any = false;
                foreach (var part in lv.Parts)
                    any |= part.CastShadows && part.Material.CastShadows;
                if (lv.CastShadows && any)
                    cast |= 1u << l;
                ProtoMeta[o + 12 + l] = F(lv.Within);
            }
            ProtoMeta[o + 10] = cast;
            _protoCastMask[p] = cast;
            ProtoMeta[o + 11] = (uint)ProtoListOffset[p];
        }
        ListsPerView = lists;
        _maxReach = 0f;
        for (int p = 0; p < np; p++)
            _maxReach = MathF.Max(_maxReach, _protos[p].Levels[^1].Within + BitConverter.UInt32BitsToSingle(ProtoMeta[p * ProtoWords + 9]));
        BuildGroups();
        StorageVersion++;
    }
    private static uint F(float v) => BitConverter.SingleToUInt32Bits(v);

    private readonly record struct GroupKey(Material Mat, bool Dither, int Stride, bool Colors, string Attrs);
    private static string AttrSig(Mesh m)
    {
        var a = m.CustomAttributes;
        if (a.Count == 0)
            return "";
        var names = new List<string>();
        foreach (var x in a)
        if (!x.PerInstance)
            names.Add(x.Name + x.ItemSize);
        names.Sort(StringComparer.Ordinal);
        return string.Join(",", names);
    }

    private void BuildGroups()
    {
        foreach (var g in Groups)
            g.Merged.Dispose();
        Groups.Clear();
        var keyOf = new Dictionary<GroupKey, int>();
        var members = new List<List<(int p, int l, int k)>>();
        for (int p = 0; p < _protos.Count; p++)
            for (int l = 0; l < _protos[p].Levels.Count; l++)
            {
                var lv = _protos[p].Levels[l];
                for (int k = 0; k < lv.Parts.Count; k++)
                {
                    var part = lv.Parts[k];
                    var key = new GroupKey(part.Material, lv.Dither && _protos[p].Band > 0f, part.Mesh.Stride, part.Mesh.HasColors, AttrSig(part.Mesh));
                    if (!keyOf.TryGetValue(key, out int gi))
                    {
                        gi = members.Count;
                        keyOf[key] = gi;
                        members.Add(new());
                        Groups.Add(new DrawGroup { Mat = part.Material, Dither = key.Dither, Proto0 = p });
                    }
                    members[gi].Add((p, l, k));
                }
            }
        if (_drawOrder == InstanceDrawOrder.NearFirst)   // [wyrdmark-flora] level-major: near levels first (early-Z for cut-outs)
            foreach (var m in members)
                m.Sort((a, b) => a.l != b.l ? a.l.CompareTo(b.l) : a.p != b.p ? a.p.CompareTo(b.p) : a.k.CompareTo(b.k));
        var entries = new List<DrawEntry>();
        for (int gi = 0; gi < Groups.Count; gi++)
        {
            var g = Groups[gi];
            g.FirstEntry = entries.Count;
            // merged geometry: every distinct mesh of the group once
            var meshes = new List<Mesh>();
            var at = new Dictionary<Mesh, int>(ReferenceEqualityComparer.Instance);
            foreach (var (p, l, k) in members[gi])
            {
                var m = _protos[p].Levels[l].Parts[k].Mesh;
                if (!at.ContainsKey(m))
                {
                    at[m] = meshes.Count;
                    meshes.Add(m);
                }
            }
            var (merged, first, count) = Merge(meshes);
            g.Merged = merged;
            foreach (var (p, l, k) in members[gi])
            {
                var part = _protos[p].Levels[l].Parts[k];
                int mi = at[part.Mesh];
                bool casts = _protos[p].Levels[l].CastShadows && part.CastShadows && part.Material.CastShadows;
                g.Casts |= casts;
                entries.Add(new DrawEntry { Proto = p, Level = l, Part = k, Group = gi, FirstIndex = first[mi], IndexCount = count[mi], ListLocal = ProtoListOffset[p] + l, Casts = casts });
            }
            g.EntryCount = entries.Count - g.FirstEntry;
        }
        Entries = entries.ToArray();
    }

    /// <summary>One vertex / index buffer for several meshes of one layout (vertices concatenated, 32-bit indices rebased,
    /// per-vertex custom attributes concatenated): the meshes of a group are ranges of it, so one multi-draw covers them all.</summary>
    private static (Mesh merged, int[] first, int[] count) Merge(List<Mesh> meshes)
    {
        int stride = meshes[0].Stride;
        bool colors = meshes[0].HasColors;
        int nv = 0, ni = 0;
        var first = new int[meshes.Count];
        var count = new int[meshes.Count];
        foreach (var m in meshes)
        {
            nv += m.VertexCount;
            ni += RangeOf(m).count;
        }
        var v = new float[nv * stride];
        var idx = new uint[ni];
        var attrs = new List<(string name, int size)>();
        foreach (var a in meshes[0].CustomAttributes)
        if (!a.PerInstance)
            attrs.Add((a.Name, a.ItemSize));
        var ad = new float[attrs.Count][];
        for (int i = 0; i < attrs.Count; i++)
            ad[i] = new float[nv * attrs[i].size];
        int vb = 0, ib = 0;
        for (int mi = 0; mi < meshes.Count; mi++)
        {
            var m = meshes[mi];
            m.VertexData.CopyTo(v.AsSpan(vb * stride));
            var (s, n) = RangeOf(m);
            first[mi] = ib;
            count[mi] = n;
            if (m.IndexCount == 0)
            for (int i = 0; i < n; i++)
                idx[ib + i] = (uint)(vb + s + i);
            else if (m.Indices32.Length > 0)
            {
                var src = m.Indices32;
                for (int i = 0; i < n; i++)
                    idx[ib + i] = (uint)(vb + (int)src[s + i]);
            }
            else
            {
                var src = m.Indices16;
                for (int i = 0; i < n; i++)
                    idx[ib + i] = (uint)(vb + src[s + i]);
            }
            for (int a = 0; a < attrs.Count; a++)
            {
                var at = m.GetAttribute(attrs[a].name) ?? throw new ArgumentException($"InstancePool: mesh lacks attribute '{attrs[a].name}'");
                if (at.CpuReleased)
                    throw new InvalidOperationException($"InstancePool: attribute '{at.Name}' released its CPU copy; add the prototype before the upload");
                int size = attrs[a].size;
                var src = at.Data;
                int st = at.Buffer?.Stride ?? size;
                int off = at.Offset;
                for (int i = 0; i < m.VertexCount; i++)
                for (int c = 0; c < size; c++)
                    ad[a][(vb + i) * size + c] = src[i * st + off + c];
            }
            vb += m.VertexCount;
            ib += n;
        }
        var merged = new Mesh(v, idx, skinned: false, colors: colors) { FrustumCulled = false, CpuCopy = MeshCpuCopy.Release };
        for (int a = 0; a < attrs.Count; a++)
            merged.SetAttribute(attrs[a].name, ad[a], attrs[a].size).ReleaseCpuAfterUpload = true;
        return (merged, first, count);
    }
    private static (int start, int count) RangeOf(Mesh m)
    {
        int total = m.IndexCount > 0 ? m.IndexCount : m.VertexCount;
        int s = Math.Min(m.DrawStart, total), n = total - s;
        if (m.DrawCount >= 0 && m.DrawCount < n)
            n = m.DrawCount;
        return (s, n);
    }

    // ── per render: planning (list capacities from chunk bounds) ──

    private readonly List<InstancePoolFrame> _frames = new();
    /// <summary>The per-render state of <paramref name="owner"/> (a renderer) for this pool.</summary>
    internal InstancePoolFrame FrameFor(object owner)
    {
        foreach (var f in _frames)
        if (ReferenceEquals(f.Owner, owner))
            return f;
        var nf = new InstancePoolFrame(this, owner);
        _frames.Add(nf);
        return nf;
    }
    internal void DropFrame(InstancePoolFrame f)
    {
        f.Dispose();
        _frames.Remove(f);
    }

    /// <summary>The lists' capacities this render: per view, prototype and level, the instances of the chunks whose bounds the
    /// view can see and whose distance range allows the level — an upper bound of what the per-instance pass can emit, so the
    /// compacted entries are packed without a GPU prefix sum and never overflow.</summary>
    internal void Plan(InstancePoolFrame f, ReadOnlySpan<InstanceView> views, Vector3 cam)
    {
        EnsureLayout();
        int V = Math.Min(views.Length, MaxViews), LP = ListsPerView;
        f.ViewCount = V;
        f.Camera = cam;
        f.LodScale = LodScale;
        for (int i = 0; i < V; i++)
            f.Views[i] = views[i];
        int nl = V * LP;
        if (f.ListCap.Length < nl)
        {
            f.ListCap = new int[nl];
            f.ListBase = new int[nl];
        }
        var cap = f.ListCap;
        Array.Clear(cap, 0, nl);
        float ls = LodScale;
        if (f.ChunkViews.Length < _chunkHigh)
            f.ChunkViews = new ulong[Math.Max(_chunkHigh, f.ChunkViews.Length * 2)];
        f.Work.Clear();
        for (int cs = 0; cs < _chunkHigh; cs++)
        {
            ref var c = ref _chunks[cs];
            f.ChunkViews[cs] = 0;
            if (!c.Alive || c.Count == 0)
                continue;
            // distance range of the chunk's instance origins to the camera, and the scale range; beyond every prototype's
            // draw distance (at the chunk's largest scale) nothing of it is drawn or casts
            var cl = Vector3.Clamp(cam, c.OMin, c.OMax);
            float dmin = Vector3.Distance(cam, cl);
            if (dmin * 0.999f - 1e-3f > _maxReach * ls * MathF.Max(1f, c.SMax))
                continue;
            // the views that see the chunk's box (an instance's box lies inside it: the others can't see any of its instances)
            var wb = new Bounds(c.WMin, c.WMax);
            var wc = wb.Center;
            var we = wb.Extents;
            ulong seen = 0;
            for (int v = 0; v < V; v++)
            if (f.Views[v].Sees(wc, we, inflate: true))
                seen |= 1UL << v;
            if (seen == 0)
                continue;
            var far = new Vector3(MathF.Max(MathF.Abs(cam.X - c.OMin.X), MathF.Abs(cam.X - c.OMax.X)), MathF.Max(MathF.Abs(cam.Y - c.OMin.Y), MathF.Abs(cam.Y - c.OMax.Y)), MathF.Max(MathF.Abs(cam.Z - c.OMin.Z), MathF.Abs(cam.Z - c.OMax.Z)));
            float dmax = far.Length();
            ulong used = 0;
            for (int h = 0; h < c.HistProto.Length; h++)
            {
                int p = c.HistProto[h], n = c.HistCount[h];
                if ((ProtoMeta[p * ProtoWords + 7] & 2u) != 0)
                    continue;   // a hidden prototype
                if (!LevelRange(p, dmin * 0.999f - 1e-3f, dmax * 1.001f + 1e-3f, c.SMin, c.SMax, ls, out int lo, out int hi))
                    continue;
                int lb = ProtoListOffset[p];
                int levels = _protos[p].Levels.Count;
                uint cast = _protoCastMask[p];
                float size = _protoRadius[p] * c.SMax;
                for (int v = 0; v < V; v++)
                {
                    if ((seen & (1UL << v)) == 0)
                        continue;
                    ref readonly var vw = ref f.Views[v];
                    int vb = v * LP + lb;
                    if (vw.Kind == 0)
                    {
                        for (int l = lo; l <= hi; l++)
                            cap[vb + l] += n;
                        used |= 1UL << v;
                        continue;
                    }
                    // a shadow view: the camera's level (or the next one, past half a band), raised to the rule's MinLod
                    if (size < vw.MinSize * 0.999f || dmax * 1.001f + 1e-3f < vw.MinDist || dmin * 0.999f - 1e-3f > vw.MaxDist)
                        continue;
                    int s0 = Math.Min(Math.Max(lo, vw.MinLod), levels - 1), s1 = Math.Min(Math.Max(hi, vw.MinLod), levels - 1);
                    for (int l = s0; l <= s1; l++)
                    if ((cast & (1u << l)) != 0)
                    {
                        cap[vb + l] += n;
                        used |= 1UL << v;
                    }
                }
            }
            f.ChunkViews[cs] = used;
            if (used != 0)
            foreach (var pg in c.Pages)
                f.Work.Add(pg);
        }
        int total = 0;
        for (int i = 0; i < nl; i++)
        {
            f.ListBase[i] = total;
            total += cap[i];
        }
        f.EntryCapacity = total;
    }

    /// <summary>Levels an instance of prototype <paramref name="p"/> can take (camera view, band included) for origin
    /// distances in [dmin, dmax] and scales in [smin, smax]; false when every such instance is beyond the draw distance.</summary>
    private bool LevelRange(int p, float dmin, float dmax, float smin, float smax, float ls, out int lo, out int hi)
    {
        var pr = _protos[p];
        int o = p * ProtoWords;
        int n = pr.Levels.Count;
        float band = BitConverter.UInt32BitsToSingle(ProtoMeta[o + 9]);
        bool sc = pr.ScaleDistances;
        float kHi = ls * (sc ? smax : 1f), kLo = ls * (sc ? smin : 1f);
        lo = -1;
        hi = -1;
        // nearest instance, largest scale: the finest level it can take
        for (int l = 0; l < n; l++)
        if (dmin < (pr.Levels[l].Within + band) * kHi)
        {
            lo = l;
            break;
        }
        if (lo < 0)
            return false;
        // farthest instance, smallest scale: the coarsest (+1 in the band: the incoming level)
        hi = n - 1;
        for (int l = 0; l < n; l++)
        if (dmax < (pr.Levels[l].Within + band) * kLo)
        {
            hi = Math.Min(n - 1, l + (band > 0f ? 1 : 0));
            break;
        }
        if (hi < lo)
            hi = lo;
        return true;
    }

    // ── the CPU reference cull (GL 4.1 path, and the gate's reference): the GPU pass, instance for instance ──

    /// <summary>Cull every slot for <paramref name="f"/>'s planned views on the CPU (parallel), writing the compacted entries
    /// exactly as the GPU pass does (each list's order differs: compare sorted). Uses <see cref="Plan"/>'s bases and capacities.</summary>
    internal void CullCpu(InstancePoolFrame f)
    {
        int nl = f.ViewCount * ListsPerView;
        if (f.CpuCount.Length < nl)
            f.CpuCount = new int[nl];
        Array.Clear(f.CpuCount, 0, nl);
        if (f.CpuEntries.Length < f.EntryCapacity)
            f.CpuEntries = new uint[Math.Max(f.EntryCapacity, f.CpuEntries.Length * 3 / 2)];
        // only the pages of chunks some view can see (Plan's ChunkViews / Work): the rest can't emit anything
        f.CpuBody ??= (w0, w1) => { for (int w = w0; w < w1; w++) { int pg = f.Work[w]; for (int s = pg * PageSize; s < (pg + 1) * PageSize; s++) CullSlot(f, s); } };
        Jobs.For(f.Work.Count, Math.Max(1, 1024 / PageSize), f.CpuBody);
    }

    /// <summary>One slot's classification against the planned views (mirrors the WGSL <c>cull</c> kernel operation for
    /// operation: same plane test as <see cref="Frustum.Intersects"/>, same squared-distance level tests, same fade code).</summary>
    internal void CullSlot(InstancePoolFrame f, int s)
    {
        var r = Rec.AsSpan(s * Stride * 4, 16);
        uint proto = BitConverter.SingleToUInt32Bits(r[12]);
        if (proto == 0xFFFFFFFFu)
            return;
        uint chunk = BitConverter.SingleToUInt32Bits(r[13]), gen = BitConverter.SingleToUInt32Bits(r[14]);
        if (chunk >= (uint)ChunkTable.Length || ChunkTable[chunk] != ((gen << 1) | 1u))
            return;
        if ((Hidden[s >> 5] & (1u << (s & 31))) != 0)
            return;
        if (!Classify(r, proto, f.Camera, f.LodScale, out var c, out var e, out float d2, out int lvl, out bool inBand, out uint q, out float size))
            return;
        var pm = ProtoMeta.AsSpan((int)proto * ProtoWords, ProtoWords);
        uint n = pm[8], cast = pm[10], lo = pm[11];
        ulong views = chunk < (uint)f.ChunkViews.Length ? f.ChunkViews[chunk] : ulong.MaxValue;
        for (int v = 0; v < f.ViewCount; v++)
        {
            if ((views & (1UL << v)) == 0)
                continue;   // (exact: the chunk's box holds the instance's)
            ref readonly var vw = ref f.Views[v];
            if (!vw.Sees(c, e, inflate: false))
                continue;
            if (vw.Kind == 0)
            {
                if (!inBand)
                    Emit(f, v, lo + (uint)lvl, (uint)s | (127u << 24));
                else
                {
                    if (q > 0u)
                        Emit(f, v, lo + (uint)lvl, (uint)s | (q << 24));
                    if ((uint)lvl + 1u < n && q < 127u)
                        Emit(f, v, lo + (uint)lvl + 1u, (uint)s | (q << 24) | 0x80000000u);
                }
            }
            else
            {
                uint sl = (uint)lvl;
                if (inBand && q < 64u)
                    sl++;
                if (sl >= n)
                    continue;
                sl = Math.Min(Math.Max(sl, (uint)vw.MinLod), n - 1u);
                if ((cast & (1u << (int)sl)) == 0)
                    continue;
                if (size < vw.MinSize || d2 < vw.MinDist * vw.MinDist || d2 > vw.MaxDist * vw.MaxDist)
                    continue;
                Emit(f, v, lo + sl, (uint)s | (127u << 24));
            }
        }
    }

    private void Emit(InstancePoolFrame f, int v, uint ll, uint code)
    {
        int li = v * ListsPerView + (int)ll;
        int k = Interlocked.Increment(ref f.CpuCount[li]) - 1;
        if (k < f.ListCap[li])
            f.CpuEntries[f.ListBase[li] + k] = code;
    }

    /// <summary>World bounds, camera distance and level of one record (shared by the CPU cull and the gate).</summary>
    internal bool Classify(ReadOnlySpan<float> r, uint proto, Vector3 cam, float lodScale, out Vector3 c, out Vector3 e, out float d2, out int lvl, out bool inBand, out uint q, out float size)
    {
        var pm = ProtoMeta.AsSpan((int)proto * ProtoWords, ProtoWords);
        c = default;
        e = default;
        d2 = 0;
        lvl = -1;
        inBand = false;
        q = 127u;
        size = 0;
        if ((pm[7] & 2u) != 0)
            return false;   // a hidden prototype
        float lcx = BitConverter.UInt32BitsToSingle(pm[0]), lcy = BitConverter.UInt32BitsToSingle(pm[1]), lcz = BitConverter.UInt32BitsToSingle(pm[2]);
        float lex = BitConverter.UInt32BitsToSingle(pm[4]), ley = BitConverter.UInt32BitsToSingle(pm[5]), lez = BitConverter.UInt32BitsToSingle(pm[6]);
        float radius = BitConverter.UInt32BitsToSingle(pm[3]);
        c = new Vector3(lcx * r[0] + lcy * r[4] + lcz * r[8] + r[3], lcx * r[1] + lcy * r[5] + lcz * r[9] + r[7], lcx * r[2] + lcy * r[6] + lcz * r[10] + r[11]);
        e = new Vector3(MathF.Abs(r[0]) * lex + MathF.Abs(r[4]) * ley + MathF.Abs(r[8]) * lez,
                        MathF.Abs(r[1]) * lex + MathF.Abs(r[5]) * ley + MathF.Abs(r[9]) * lez,
                        MathF.Abs(r[2]) * lex + MathF.Abs(r[6]) * ley + MathF.Abs(r[10]) * lez);
        float dx = r[3] - cam.X, dy = r[7] - cam.Y, dz = r[11] - cam.Z;
        d2 = dx * dx + dy * dy + dz * dz;
        float s0 = MathF.Sqrt(r[0] * r[0] + r[1] * r[1] + r[2] * r[2]);
        float s1 = MathF.Sqrt(r[4] * r[4] + r[5] * r[5] + r[6] * r[6]), s2 = MathF.Sqrt(r[8] * r[8] + r[9] * r[9] + r[10] * r[10]);
        size = radius * MathF.Max(s0, MathF.Max(s1, s2));
        float k = lodScale;
        if ((pm[7] & 1u) != 0)
            k *= s0;
        float b = BitConverter.UInt32BitsToSingle(pm[9]) * k;
        uint n = pm[8];
        lvl = -1;
        inBand = false;
        q = 127u;
        float t = 0f;
        for (int l = 0; l < (int)n; l++)
        {
            t = BitConverter.UInt32BitsToSingle(pm[12 + l]) * k;
            float a = t - b;
            if (a > 0f && d2 < a * a)
            {
                lvl = l;
                break;
            }
            float z = t + b;
            if (d2 < z * z)
            {
                lvl = l;
                inBand = b > 0f;
                break;
            }
        }
        if (lvl < 0)
            return false;
        if (inBand)
        {
            float x = Math.Clamp((MathF.Sqrt(d2) - (t - b)) / (2f * b), 0f, 1f);
            float sm = x * x * (3f - 2f * x);
            q = (uint)MathF.Floor((1f - sm) * 127f + 0.5f);
        }
        return true;
    }

    // ── GPU resources (both backends): the record buffer (a buffer texture); the compacted entries are per frame ──

    internal uint RecBuf, RecTex;
    private int _recFloats;
    /// <summary>[WebGPU] The compute side (Rhi.RhiInstancePool: prototype / entry tables, chunk + hide bits, pipelines).</summary>
    internal IDisposable? Gpu;

    /// <summary>Upload what changed in the records (dirty pages; everything after a reallocation) into the buffer texture.</summary>
    internal unsafe void SyncRecords(GfxContext gl)
    {
        int floats = Math.Max(4, Slots * Stride * 4);
        if (RecBuf == 0)
        {
            RecBuf = gl.GenBuffer();
            RecTex = gl.GenTexture();
        }
        if (floats <= _recFloats && _dirtyPages.Count == 0 && _dirtySlots.Count == 0)
            return;
        gl.BindBuffer(BufferTargetARB.TextureBuffer, RecBuf);
        if (floats > _recFloats)
        {
            int cap = Math.Max(floats, Rec.Length);
            fixed (float* p = Rec)
                gl.BufferData(BufferTargetARB.TextureBuffer, (nuint)(cap * 4), p, BufferUsageARB.DynamicDraw);
            RenderStats.Upload(cap * 4L);
            gl.BindTexture(TextureTarget.TextureBuffer, RecTex);
            gl.TexBuffer(TextureTarget.TextureBuffer, SizedInternalFormat.Rgba32f, RecBuf);
            gl.BindTexture(TextureTarget.TextureBuffer, 0);
            _recFloats = cap;
        }
        else
        {
            _dirtyPages.Sort();
            int pf = PageSize * Stride * 4;
            fixed (float* p = Rec)
            {
                int i = 0;
                while (i < _dirtyPages.Count)
                {
                    int a = _dirtyPages[i], b = a;
                    while (i + 1 < _dirtyPages.Count && _dirtyPages[i + 1] == b + 1)
                    {
                        i++;
                        b++;
                    }
                    i++;
                    gl.BufferSubData(BufferTargetARB.TextureBuffer, (nint)(a * pf * 4), (nuint)((b - a + 1) * pf * 4), p + a * pf);
                    RenderStats.Upload((b - a + 1) * pf * 4L);
                }
            }
        }
        if (floats <= _recFloats || _dirtySlots.Count > 0)
        {
            int rf = Stride * 4;
            fixed (float* p = Rec)
                foreach (int sl in _dirtySlots)
                {
                    if (_pageDirty[sl / PageSize] || (sl + 1) * rf > _recFloats)
                        continue;   // (went up with its page)
                    gl.BufferSubData(BufferTargetARB.TextureBuffer, (nint)(sl * rf * 4), (nuint)(rf * 4), p + sl * rf);
                    RenderStats.Upload(rf * 4L);
                }
        }
        _dirtySlots.Clear();
        foreach (var pg in _dirtyPages)
            _pageDirty[pg] = false;
        _dirtyPages.Clear();
        gl.BindBuffer(BufferTargetARB.TextureBuffer, 0);
    }

    /// <summary>Bind the record buffer for the vertex stage (unit 14).</summary>
    internal void BindRecords(GfxContext gl)
    {
        gl.ActiveTexture(TextureUnit.Texture0 + GpuInstGlsl.RecordUnit);
        gl.BindTexture(TextureTarget.TextureBuffer, RecTex);
        gl.ActiveTexture(TextureUnit.Texture0);
    }

    public override void Unload()
    {
        var gl = Gfx.Ctx;
        if (RecBuf != 0)
        {
            gl.DeleteBuffer(RecBuf);
            gl.DeleteTexture(RecTex);
            RecBuf = RecTex = 0;
            _recFloats = 0;
        }
        foreach (var f in _frames)
            f.Dispose();
        _frames.Clear();
        Gpu?.Dispose();
        Gpu = null;
        foreach (var g in Groups)
            g.Merged.Dispose();
        Groups.Clear();
        _layoutDirty = true;
        HiddenDirtyLo = 0;
        HiddenDirtyHi = Hidden.Length;
        ChunkDirtyLo = 0;
        ChunkDirtyHi = _chunkHigh;
        for (int pg = 0; pg < _pageHigh; pg++)
            MarkPageDirty(pg);
    }

    private sealed class PoolData : IComponentData
    {
        public PoolData(string name)
        {
            Name = name;
        }
        public string Name
        {
            get; set;
        }
        public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }
}

/// <summary>[wyrdmark-gpuinst] One renderer's per-render state of a pool: its views, the planned lists, the CPU path's
/// counts and entries, the compacted-entry buffer and (WebGPU) the per-render tables of the compute pass. Several renderers
/// draw one pool in one frame (the world, a planar reflection inside it, a probe capture), each with its own frame.</summary>
internal sealed class InstancePoolFrame : IDisposable
{
    public readonly InstancePool Pool;
    public readonly object Owner;
    public int ViewCount;
    public readonly InstanceView[] Views = new InstanceView[InstancePool.MaxViews];
    /// <summary>Renderer view → this frame's view (-1: the pool is not culled for it).</summary>
    public readonly int[] ViewMap = new int[InstancePool.MaxViews];
    public Vector3 Camera;
    public float LodScale = 1f;
    public int[] ListBase = Array.Empty<int>(), ListCap = Array.Empty<int>();
    public int EntryCapacity;
    public int[] CpuCount = Array.Empty<int>();
    public uint[] CpuEntries = Array.Empty<uint>();
    public Action<int, int>? CpuBody;
    /// <summary>Per chunk slot: the views (bits) that can see one of its instances this render (Plan); 0 = skipped.</summary>
    public ulong[] ChunkViews = Array.Empty<ulong>();
    /// <summary>The pages of the chunks some view can see (the CPU cull's work list).</summary>
    public readonly List<int> Work = new();
    public uint EntryBuf;
    private int _entryCap;
    /// <summary>[WebGPU] Rhi.RhiInstancePool.FrameGpu.</summary>
    public IDisposable? Gpu;
    public bool CulledOnGpu;
    public InstancePoolFrame(InstancePool pool, object owner)
    {
        Pool = pool;
        Owner = owner;
    }

    /// <summary>The compacted-entry buffer (a vertex stream: one uint per drawn instance), at least <paramref name="entries"/> long.</summary>
    public unsafe void EnsureEntries(GfxContext gl, int entries)
    {
        if (EntryBuf == 0)
            EntryBuf = gl.GenBuffer();
        if (entries <= _entryCap && _entryCap > 0)
            return;
        int cap = Math.Max(1024, Math.Max(entries, _entryCap * 3 / 2));
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, EntryBuf);
        gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(cap * 4), null, BufferUsageARB.DynamicDraw);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
        _entryCap = cap;
    }
    public int EntryCapacityAllocated => _entryCap;

    /// <summary>Upload the CPU cull's entries (GL path).</summary>
    public unsafe void UploadCpuEntries(GfxContext gl)
    {
        EnsureEntries(gl, EntryCapacity);
        if (EntryCapacity == 0)
            return;
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, EntryBuf);
        fixed (uint* p = CpuEntries)
            gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(EntryCapacity * 4), p);
        RenderStats.Upload(EntryCapacity * 4L);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, 0);
    }

    /// <summary>Instances this frame's view <paramref name="v"/> drew at list <paramref name="listLocal"/> on the CPU path.</summary>
    public int CpuListCount(int v, int listLocal)
    {
        int li = v * Pool.ListsPerView + listLocal;
        return Math.Min(CpuCount[li], ListCap[li]);
    }

    public void Dispose()
    {
        if (EntryBuf != 0)
        {
            Gfx.Ctx.DeleteBuffer(EntryBuf);
            EntryBuf = 0;
            _entryCap = 0;
        }
        Gpu?.Dispose();
        Gpu = null;
    }
}

/// <summary>[wyrdmark-gpuinst] One view an <see cref="InstancePool"/> is culled for (camera, a shadow map, a point-light face).</summary>
internal struct InstanceView
{
    public Vector4 P0, P1, P2, P3, P4, P5;
    /// <summary>[wyrdmark-perf-render] Extra culling planes (inward normals, like P0–P5; (0, 0, 0, 1) = none): a shadow view's
    /// receiver extrusion (<see cref="MeshRenderer.ShadowReceiverPlanes"/>) — casters whose shadow cannot reach anything visible.</summary>
    public Vector4 P6, P7, P8, P9, P10, P11;
    /// <summary>xyz centre, w radius (&gt; 0: a point light's range — boxes beyond it are skipped first).</summary>
    public Vector4 Sphere;
    /// <summary>0 = the camera (draws levels with their crossfade), 1 = a shadow view (one level per instance, the rule).</summary>
    public int Kind;
    public int MinLod;
    public float MinSize, MinDist, MaxDist;
    /// <summary>What this view is (diagnostics): -1 camera, 0..3 cascade, 10 sun box, 20+k spot, 100 + light×6 + face point.</summary>
    public int Tag;

    public static InstanceView Of(in Frustum f, int kind, in InstanceShadowRule rule, int tag, Vector4 sphere = default)
    {
        Span<Vector4> p = stackalloc Vector4[6];
        f.CopyPlanes(p);
        var none = new Vector4(0, 0, 0, 1);
        return new InstanceView
        {
            P0 = p[0],
            P1 = p[1],
            P2 = p[2],
            P3 = p[3],
            P4 = p[4],
            P5 = p[5],
            P6 = none,
            P7 = none,
            P8 = none,
            P9 = none,
            P10 = none,
            P11 = none,
            Sphere = sphere,
            Kind = kind,
            Tag = tag,
            MinLod = Math.Clamp(rule.MinLod, 0, InstancePool.MaxLevels - 1),
            MinSize = rule.MinSize,
            MinDist = rule.MinDistance,
            MaxDist = rule.MaxDistance
        };
    }

    /// <summary>Frustum (and light sphere) test of a world box — <see cref="Frustum.Intersects"/>'s arithmetic. With
    /// <paramref name="inflate"/> (the planner's chunk test) a hair looser, so a chunk is never rejected where one of its
    /// instances passes.</summary>
    public readonly bool Sees(Vector3 c, Vector3 e, bool inflate)
    {
        if (inflate)
            e = e * 1.0001f + new Vector3(1e-3f);
        if (Sphere.W > 0f)
        {
            float qx = MathF.Max(MathF.Abs(c.X - Sphere.X) - e.X, 0f), qy = MathF.Max(MathF.Abs(c.Y - Sphere.Y) - e.Y, 0f), qz = MathF.Max(MathF.Abs(c.Z - Sphere.Z) - e.Z, 0f);
            if (qx * qx + qy * qy + qz * qz > Sphere.W * Sphere.W)
                return false;
        }
        return !Out(P0, c, e) && !Out(P1, c, e) && !Out(P2, c, e) && !Out(P3, c, e) && !Out(P4, c, e) && !Out(P5, c, e)
            && !Out(P6, c, e) && !Out(P7, c, e) && !Out(P8, c, e) && !Out(P9, c, e) && !Out(P10, c, e) && !Out(P11, c, e);   // [wyrdmark-perf-render]
    }
    private static bool Out(in Vector4 p, in Vector3 c, in Vector3 e)
    {
        float dist = p.X * c.X + p.Y * c.Y + p.Z * c.Z + p.W;
        float reach = MathF.Abs(p.X) * e.X + MathF.Abs(p.Y) * e.Y + MathF.Abs(p.Z) * e.Z;
        return dist + reach < 0f;
    }
}

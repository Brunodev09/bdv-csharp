// [wyrdmark-terrain] The engine's GPU open-world terrain (docs/native/terrain.md).
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace BdvEngine;

/// <summary>Counters of one <see cref="TerrainComponent"/> (the editor's Stats / Inspector, gates, benches).</summary>
/// <summary>[wyrdmark-editor] <see cref="TerrainComponent.VisitTiles"/>: a tile's level, node index (origin = index × NodeSize(level)),
/// residency, state and height range.</summary>
public delegate void TerrainTileVisitor(int level, int ix, int iz, bool resident, int state, float minY, float maxY);

public sealed class TerrainStats
{
    /// <summary>Instances (node quadrants) in the camera draw and in the shadow draw this frame.</summary>
    public int MainInstances, ShadowInstances;
    /// <summary>Triangles of the camera draw (grid + skirts).</summary>
    public long MainTriangles, ShadowTriangles;
    /// <summary>[wyrdmark-terrain] Spatial clusters the shadow casters are drawn in (each culled per shadow view by its bounds).</summary>
    public int ShadowClusters;
    /// <summary>Tiles resident on the GPU, generating / queued, uploaded this frame, generated so far, evicted so far.</summary>
    public int Resident, Pending, Uploaded, Requests;
    public long Generated, Evicted, EditRefreshes;
    /// <summary>Selection (quadtree walk + instance lists) and upload milliseconds this frame (main thread).</summary>
    public double SelectMs, UploadMs, EditMs;
    /// <summary>Mean worker milliseconds per generated tile.</summary>
    public double TileMs;
    /// <summary>Deepest level drawn this frame and the per-level instance counts.</summary>
    public readonly int[] PerLevel = new int[16];
    public int PaintPages;
    /// <summary>[wyrdmark-perf-render] What the camera draw can show this frame, as bounds over its tiles and the parents they morph
    /// to: the largest mask byte per channel (layer × RGBA: the shader's <c>trM</c> values are bilinear / morph blends of these
    /// bytes, so never above them) and the highest tile height. A ground hook specialises on them (a biome / feature whose
    /// masks are 0 everywhere drawn needs no code: <c>Material.PrepareSurfaceHook</c>).</summary>
    public readonly byte[] DrawnMaskMax = new byte[16];
    public float DrawnHeightMax;
    public override string ToString() =>
        $"terrain: {MainInstances} inst ({MainTriangles / 1000.0:F0}k tris) + shadow {ShadowInstances} in {ShadowClusters} clusters, tiles {Resident} resident / {Pending} pending, " +
        $"select {SelectMs:F3} ms, upload {UploadMs:F3} ms ({Uploaded}), tile {TileMs:F2} ms";
}

/// <summary>
/// A GPU terrain for open worlds of any size (10 km and more): CDLOD over a quadtree of nodes, every node drawn as quadrants
/// of ONE shared grid mesh, displaced in the vertex shader from height tiles that live in texture arrays (no per-chunk
/// meshes), morphing smoothly between levels (no seams, no pops), 1 draw for the camera and 1 per shadow view.
/// <code>
/// var data = new TerrainData(myGenerator);                       // ITerrainProvider: heights + masks (thread-safe)
/// var terrain = new TerrainComponent(data) { Ground = TerrainShading.Standard(layers, rules) };   // or your own SurfaceHook
/// var node = new SimObject(w.NextId(), "terrain"); node.AddComponent(terrain); w.Add(node);
/// terrain.Warm(w.Camera);                                        // loading screen: everything the view needs, now
/// data.Edit(new TerrainEdit(x, z, 2, TerrainEditMode.Lower));    // dig: the GPU tiles update in place
/// float h = data.HeightAt(x, z);                                 // exact, thread-safe
/// </code>
/// <para><b>Data.</b> Tiles of (N + 3)² samples (N = 32 grid quads per node, one border ring) are generated on the terrain's
/// worker threads from the <see cref="ITerrainProvider"/> (+ edits), then uploaded within a per-frame budget into four
/// texture arrays: heights (R32F), normals (RG16F), the provider's mask layers (RGBA8, side by side) and the 1 m paint pages.
/// A node is refined only once its children's tiles are resident; until then it draws coarser (skirts hide the transient
/// cracks). Least-recently-used tiles are evicted when the pool is full.</para>
/// <para><b>Shading.</b> The terrain composes its own hook (displacement + per-pixel terrain data) in front of
/// <see cref="Ground"/>, the game's ground shading (see <see cref="TerrainGlsl"/> for what it reads), and draws with
/// <see cref="Material"/> (physical; set the ground hook's textures and uniforms on it).</para>
/// </summary>
public sealed class TerrainComponent : BaseComponent
{
    // ── layout constants ────────────────────────────────────────────────────────────────────────────────────────────
    /// <summary>Grid quads per node side.</summary>
    public const int N = 32;
    /// <summary>Quads per drawn quadrant side.</summary>
    public const int Q = N / 2;
    /// <summary>Tile texels per side (N + 1 vertices + a 1-texel border).</summary>
    public const int T = N + 3;
    public const int MaxLevels = 16;

    public readonly TerrainData Data;

    // ── settings (plain fields: the inspector edits them live) ───────────────────────────────────────────────────────
    /// <summary>Node size at level 0 (metres; vertex spacing = LeafSize / 32). 32 → 1 m vertices near the eye.</summary>
    public readonly int LeafSize;
    /// <summary>Levels (0 … Levels − 1); the top level's nodes are the roots.</summary>
    public readonly int Levels;
    /// <summary>LOD distance per node size: level L is used up to LodRatio × its node size from the eye (3 → 96 m of 1 m
    /// triangles; ~8 px triangles everywhere at 1600×900, 60°).</summary>
    public float LodRatio = 3f;
    /// <summary>Where morphing starts inside a level's ring (0 = its inner edge, 1 = its outer edge).</summary>
    public float MorphStart = 0.6f;
    /// <summary>Nothing is drawn beyond this distance (metres).</summary>
    public float ViewDistance = 8000f;
    /// <summary>Shadow casters within this distance of the eye (−1 = the sun cascades' MaxDistance × 1.25 + 50).</summary>
    public float ShadowDistance = -1f;
    /// <summary>Far sun cascades (from 1 on) cast with a half-resolution grid (their texels are coarse anyway).</summary>
    public bool CoarseFarShadows = true;
    /// <summary>[wyrdmark-terrain] The shadow casters carry their bounds (<see cref="InstancedMeshComponent.CullBounds"/>), so a shadow
    /// view that can't see them — a spot light or point-light face elsewhere — doesn't draw them. &gt; 0: also split them by world
    /// cell (metres), each cell its own bounded component, so a sun cascade draws only the cells its box (extruded toward the sun)
    /// touches — more draws; on WYRDMARK's board no measurable win over one. ≤ 0 (default) = one bounded caster.</summary>
    public float ShadowClusterSize = 0f;
    /// <summary>Tiles requested ahead of need: children are fetched within PrefetchScale × their range.</summary>
    public float PrefetchScale = 1.3f;
    /// <summary>GPU uploads per frame (tiles) and their time budget.</summary>
    public int UploadsPerFrame = 32;
    public double UploadBudgetMs = 2.0;
    /// <summary>Debug: 0 shaded · 1 LOD level · 2 morph · 3 normal · 4 mask 0 · 5 paint · 6 tile slot.</summary>
    public int DebugView;
    /// <summary>Keep the current selection (fly around it to inspect LODs).</summary>
    public bool FreezeLod;
    /// <summary>Frustum-cull node quadrants on the CPU (the camera draw); off = every selected node is drawn.</summary>
    public bool Cull = true;
    /// <summary>The camera that drives LOD (null = the world's camera).</summary>
    public Camera? Camera;
    /// <summary>Aspect for culling when the window size is unknown.</summary>
    public float FallbackAspect = 16f / 9f;

    public readonly TerrainStats Stats = new();

    /// <summary>The terrain's material (physical, casts and receives). Set the ground hook's textures / uniforms on it.</summary>
    public readonly Material Material;
    private SurfaceHook? _ground;
    /// <summary>The game's ground shading (a surface hook whose Fragment reads trN, trM0…, trPaint — <see cref="TerrainGlsl"/>).
    /// Null = a plain mask-tinted surface.</summary>
    public SurfaceHook? Ground
    {
        get => _ground; set
        {
            _ground = value;
            Recompose();
        }
    }

    // ── GPU resources ───────────────────────────────────────────────────────────────────────────────────────────────
    public Texture HeightArray { get; private set; } = null!;
    public Texture NormalArray { get; private set; } = null!;
    public Texture MaskArray { get; private set; } = null!;
    public Texture PaintArray { get; private set; } = null!;
    public Texture PageTable { get; private set; } = null!;
    public readonly int Capacity;
    private readonly int _maskLayers;
    private Mesh _grid = null!;
    private InstancedMeshComponent _main = null!;
    private MeshAttribute _mNode = null!, _mTile = null!;
    /// <summary>[wyrdmark-terrain] One spatial cluster of shadow casters: its own component (instance streams bind per mesh: its
    /// own full / half grids), node + tile streams, world bounds, and the last uploaded streams (to skip unchanged uploads).</summary>
    private sealed class Cluster
    {
        public InstancedMeshComponent Comp = null!;
        public MeshAttribute NodeAttr = null!, TileAttr = null!;
        public Mesh Full = null!, Half = null!;
        public float[] Node = Array.Empty<float>(), Tile = Array.Empty<float>(), PrevNode = Array.Empty<float>(), PrevTile = Array.Empty<float>();
        public int N, PrevN = -1, Cap;
        public long Key; public bool Live;
        public Vector3 Lo, Hi;
    }
    private readonly List<Cluster> _clusters = new();
    private readonly Dictionary<long, Cluster> _clusterOf = new();
    private readonly List<long> _clusterGone = new();
    private float[] _shBox = Array.Empty<float>();   // per shadow instance: x0, z0, size, y min (skirt included), y max
    private SimObject? _drawNode;
    private int _instCap;

    // ── tiles ───────────────────────────────────────────────────────────────────────────────────────────────────────
    private sealed class Tile
    {
        public readonly long Key; public readonly int Level, Ix, Iz;
        public int Slot = -1;
        /// <summary>The slot holds this tile's data (drawable, refinable). Independent of <see cref="State"/>: a resident
        /// tile being regenerated keeps drawing its old data until the new arrives.</summary>
        public bool Resident;
        public float[]? Heights;          // T × T final heights (CPU copy: edits, bounds) — resident data
        public float Min, Max;
        // generation outputs (worker → upload)
        public float[]? NewHeights; public Half[]? NewNormals; public byte[]? NewMasks; public float NewMin, NewMax;
        /// <summary>[wyrdmark-perf-render] The largest byte per mask channel of the resident data / of the generation in flight.</summary>
        public readonly byte[] MaskMax = new byte[16], NewMaskMax = new byte[16];
        /// <summary>The edits version the resident data includes / the generation in flight started from (edit events at
        /// or below it are already in the data).</summary>
        public int DataVersion, NewDataVersion;
        public volatile int State;        // 0 idle, 1 queued, 2 generating, 3 generated (waiting upload)
        public int LastUsed;
        public float Priority;
        public bool Regen;                // regenerate in place (edits were reloaded)
        public volatile bool Stale;       // an edit touched it while generating: throw the result away, generate again
        public double Ms;
        /// <summary>Quadtree links (the walk follows them instead of hashing keys): children by quadrant, the parent.</summary>
        public Tile? K0, K1, K2, K3, Parent;
        public Tile? Kid(int q) => q switch { 0 => K0, 1 => K1, 2 => K2, _ => K3 };
        public void SetKid(int q, Tile? c)
        {
            switch (q)
            {
                case 0:
                    K0 = c;
                    break;
                case 1:
                    K1 = c;
                    break;
                case 2:
                    K2 = c;
                    break;
                default:
                    K3 = c;
                    break;
            }
        }
        public Tile(long key, int level, int ix, int iz)
        {
            Key = key;
            Level = level;
            Ix = ix;
            Iz = iz;
        }
    }
    private readonly Dictionary<long, Tile> _tiles = new();
    private readonly Stack<int> _freeSlots = new();
    private readonly Tile?[] _slotTile;
    private static long KeyOf(int level, int ix, int iz) => ((long)level << 52) | ((long)(ix + (1 << 25)) << 26) | (long)(iz + (1 << 25));

    // workers
    private readonly List<Tile> _queue = new();          // main thread builds it each frame (priority order)
    private readonly List<Tile> _shared = new();         // workers take from it (under _qlock)
    private int _sharedNext;
    private readonly object _qlock = new();
    private readonly SemaphoreSlim _work = new(0);
    private readonly ConcurrentQueue<Tile> _done = new();
    private readonly ConcurrentBag<Half[]> _poolN = new();
    private readonly ConcurrentBag<byte[]> _poolM = new();
    private readonly ConcurrentBag<float[]> _poolH = new();
    private Thread[] _threads = Array.Empty<Thread>();
    private volatile bool _stop;
    private long _genTicks, _genCount;
    /// <summary>Worker threads generating tiles (default: cores / 2, 2–8).</summary>
    public int WorkerCount
    {
        get;
    }

    // per-level tables
    private readonly float[] _range = new float[MaxLevels];
    private readonly Vector4[] _levelU = new Vector4[MaxLevels];
    private int _frame;
    private Vector3 _eye;
    private Frustum _frustum;
    private float _shadowDist;
    private float[] _mainNode = Array.Empty<float>(), _mainTile = Array.Empty<float>(), _shNode = Array.Empty<float>(), _shTile = Array.Empty<float>();
    private int _nMain, _nShadow, _prevMain = -1;
    private int _rootX0, _rootX1, _rootZ0, _rootZ1;
    private bool _gpuReady;

    // edits
    private readonly ConcurrentQueue<TerrainEditEvent> _edits = new();
    private float[] _scratchF = new float[T * T];
    private Half[] _scratchN = new Half[T * T * 2];

    /// <param name="data">The terrain's CPU side (generator + edits).</param>
    /// <param name="leafSize">Level-0 node size in metres (vertex spacing leafSize / 32).</param>
    /// <param name="levels">Number of levels; 0 = enough for the roots to be ≥ 1/5 of the world (at most 2048 m nodes … any).</param>
    /// <param name="capacity">Tiles resident on the GPU at once.</param>
    public TerrainComponent(TerrainData data, int leafSize = 32, int levels = 0, int capacity = 1024, int workers = 0)
        : base(new TcData())
    {
        Data = data;
        LeafSize = Math.Max(N, leafSize);
        var b = data.Bounds;
        double extent = Math.Max(b.SizeX, b.SizeZ);
        if (levels <= 0)
        {
            levels = 1;
            while (levels < MaxLevels && (double)LeafSize * (1 << (levels - 1)) * 5 < extent && LeafSize * (1 << (levels - 1)) < 2048)
                levels++;
        }
        Levels = Math.Clamp(levels, 1, MaxLevels);
        Capacity = Math.Clamp(capacity, 64, 2048);
        _maskLayers = Math.Clamp(data.MaskLayers, 0, 4);
        _slotTile = new Tile?[Capacity];
        for (int i = Capacity - 1; i >= 0; i--)
            _freeSlots.Push(i);
        WorkerCount = workers > 0 ? workers : Math.Clamp(Environment.ProcessorCount / 2, 2, 8);
        Material = Materials.New("terrain").WithPhysical(0f, 0.95f);
        Material.CastShadows = true;
        Material.ReceiveShadows = true;
        Recompose();
        int topSize = NodeSize(Levels - 1);
        _rootX0 = (int)Math.Floor(b.MinX / topSize);
        _rootX1 = (int)Math.Floor((b.MaxX - 1e-6) / topSize);
        _rootZ0 = (int)Math.Floor(b.MinZ / topSize);
        _rootZ1 = (int)Math.Floor((b.MaxZ - 1e-6) / topSize);
        data.Edited += e => _edits.Enqueue(e);
    }

    /// <summary>Node size (metres) at a level.</summary>
    public int NodeSize(int level) => LeafSize << level;
    /// <summary>Vertex spacing (metres) at a level.</summary>
    public float Spacing(int level) => (float)NodeSize(level) / N;
    /// <summary>Distance up to which a level is drawn.</summary>
    public float Range(int level) => _range[Math.Clamp(level, 0, MaxLevels - 1)];

    private void Recompose() => Material.SurfaceHook = ComposeFor(_ground);

    /// <summary>[wyrdmark-perf-render] The material hook the terrain draws with for ground hook <paramref name="ground"/> (what
    /// setting <see cref="Ground"/> assigns) — e.g. to prepare a switch (<see cref="Material.PrepareSurfaceHook"/>) before making it.</summary>
    // ── [wyrdmark-perf-render] the camera draw split: tiles a specialised ground variant covers draw with its program ──
    /// <summary>The feature bits a tile can show, from its mask maxima (<see cref="TerrainStats.DrawnMaskMax"/>'s per-tile bytes)
    /// and highest height. Set by the ground's owner with <see cref="SetVariant"/>; called per drawn tile (allocation-free).</summary>
    public Func<byte[], float, int>? FeatureOf;
    private InstancedMeshComponent? _mainV;
    private MeshAttribute? _vNodeA, _vTileA;
    private float[] _vNode = Array.Empty<float>(), _vTile = Array.Empty<float>();
    private int _nV, _prevV = -1, _vFeatures = -1;
    private Material? _vMat;
    private SurfaceHook? _vGround, _vComposedFor, _vComposed;
    private bool _vOn;
    /// <summary>The variant's twin material (<see cref="Material.CreateTwin"/>: the terrain material's uniforms), null before the first.</summary>
    public Material? VariantMaterial => _vMat;
    /// <summary>The features the variant draw covers (−1: no variant) and its instances this frame.</summary>
    public int VariantFeatures => _vOn ? _vFeatures : -1;
    public int VariantInstances => _nV;

    /// <summary>[wyrdmark-perf-render] Draw every tile whose <see cref="FeatureOf"/> (with the tile it morphs to) lies inside
    /// <paramref name="features"/> with ground hook <paramref name="ground"/> — a specialised variant of <see cref="Ground"/> whose
    /// dropped code those tiles never run — in a second camera draw; the other tiles keep <see cref="Ground"/>. The switch waits
    /// until the variant's programs exist (made on a worker thread, <see cref="Material.PrepareSurfaceHook"/>): false meanwhile
    /// (call it every frame). <paramref name="ground"/> null: one draw again.</summary>
    public bool SetVariant(SurfaceHook? ground, int features)
    {
        if (ground == null || FeatureOf == null)
        {
            VariantOff();
            return true;
        }
        if (_vOn && ReferenceEquals(ground, _vGround) && features == _vFeatures)
            return true;
        if (!ReferenceEquals(_vComposedFor, ground))
        {
            _vComposed = ComposeFor(ground);
            _vComposedFor = ground;
        }
        if (!Material.PrepareSurfaceHook(_vComposed!))
            return false;
        _vMat ??= Material.CreateTwin(Material.Name + ".variant");
        _vMat.SurfaceHook = _vComposed;
        _vGround = ground;
        _vFeatures = features;
        _vOn = true;
        if (_mainV == null || _vNode.Length < _instCap * 4)
            AllocVariant(_instCap);
        return true;
    }

    /// <summary>One draw again — this frame's variant tiles move back into the main draw (a frame never misses one).</summary>
    private void VariantOff()
    {
        if (!_vOn)
            return;
        _vOn = false;
        if (_nV > 0)
        {
            if (_nMain + _nV > _instCap)
                GrowInstances();
            int n = Math.Min(_nV, _instCap - _nMain);
            Array.Copy(_vNode, 0, _mainNode, _nMain * 4, n * 4);
            Array.Copy(_vTile, 0, _mainTile, _nMain * 4, n * 4);
            _nMain += n;
            _nV = 0;
            Push();
        }
    }

    /// <summary>The union of <see cref="FeatureOf"/> over this frame's drawn tiles of levels 0…<paramref name="maxLevel"/>.</summary>
    public int NearFeatures(int maxLevel)
    {
        int f = 0;
        for (int l = 0; l <= Math.Min(maxLevel, 15); l++)
            f |= _levelFeatures[l];
        return f;
    }
    private readonly int[] _levelFeatures = new int[16];

    private void AllocVariant(int cap)
    {
        _vNode = new float[cap * 4];
        _vTile = new float[cap * 4];
        _drawNode ??= new SimObject(int.MaxValue - 7919, "terrain.draw");
        if (_mainV != null)
            _drawNode.RemoveComponent(_mainV);
        _mainV = new InstancedMeshComponent(_grid, _vMat!, cap) { FrustumCulled = false, Count = 0, ShadowCount = 0 };
        _vNodeA = _mainV.SetInstanceAttribute("aTrNode", 4, _vNode);
        _vTileA = _mainV.SetInstanceAttribute("aTrTile", 4, _vTile);
        _drawNode.AddComponent(_mainV);
        _prevV = -1;
    }

    /// <summary>[wyrdmark-perf-render] Raised every frame right after the camera's tiles were selected (<see cref="Stats"/> then
    /// describes what this frame draws: DrawnMaskMax / DrawnHeightMax) — a ground hook picks its variant here.</summary>
    public event Action? Selected;

    public SurfaceHook ComposeFor(SurfaceHook? ground)
    {
        var pre = new SurfaceHook("terrain.core")
        {
            Uniforms = TerrainGlsl.Uniforms,
            Attributes = TerrainGlsl.Attributes,
            Varyings = TerrainGlsl.Varyings,
            VertexHelpers = TerrainGlsl.VertexHelpers,
            Vertex = TerrainGlsl.VertexFor(Data.Split),   // [wyrdmark-terrain] the cell split
            FragmentHelpers = TerrainGlsl.FragmentHelpers,
            Fragment = TerrainGlsl.Prelude,
        };
        ground ??= new SurfaceHook("terrain.plain") { Fragment = "albedo = mix(vec3(0.30, 0.34, 0.18), vec3(0.42, 0.40, 0.36), smoothstep(0.25, 0.5, trSlope)); rough = 0.95;" };
        var post = new SurfaceHook("terrain.debug") { Fragment = TerrainGlsl.Debug };
        return SurfaceHook.Compose("terrain+" + ground.Key, pre, ground, post);
    }

    // ── lifecycle ───────────────────────────────────────────────────────────────────────────────────────────────────
    public override void Load()
    {
        base.Load();
        EnsureGpu();
        StartWorkers();
        // [wyrdmark-terrain] BDV_AB=terrainclusters (RenderAB): B = every caster cluster drawn into every shadow view, unculled —
        // what one caster list cast — so the same frame proves the per-view culling leaves the picture as it was
        RenderAB.Register("terrainclusters", on => { foreach (var c in _clusters) if (c.Comp != null) c.Comp.FrustumCulled = !on; });
    }
    public override void Unload()
    {
        _stop = true;
        for (int i = 0; i < _threads.Length; i++)
            _work.Release();
        foreach (var t in _threads)
            t.Join(2000);
        _threads = Array.Empty<Thread>();
        base.Unload();
    }

    private void StartWorkers()
    {
        if (_threads.Length > 0 || JobRunner != null)
            return;
        _stop = false;
        _threads = new Thread[WorkerCount];
        for (int i = 0; i < WorkerCount; i++)
        {
            _threads[i] = new Thread(WorkerLoop) { IsBackground = true, Name = "bdv-terrain-" + i, Priority = ThreadPriority.BelowNormal };
            _threads[i].Start();
        }
    }

    private void EnsureGpu()
    {
        if (_gpuReady)
            return;
        _gpuReady = true;
        var data = new TextureOptions { Srgb = false, Smooth = false, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
        var lin = new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp };
        HeightArray = Texture.CreateArray("terrain.height", T, T, Capacity, TextureFormat.R, TexelType.Float, data, register: false);
        NormalArray = Texture.CreateArray("terrain.normal", T, T, Capacity, TextureFormat.RG, TexelType.HalfFloat, lin, register: false);
        MaskArray = Texture.CreateArray("terrain.mask", T * Math.Max(1, _maskLayers), T, Capacity, TextureFormat.RGBA, TexelType.UnsignedByte, lin, register: false);
        BuildPaint(initial: true);
        _grid = BuildGrid(1, Data.Split);
        GridSplit = SplitOf(_grid);   // (each instanced component its own mesh: instance streams bind per mesh)
        AllocInstances(1024);
        Material.Set("uTrHeight", HeightArray).Set("uTrNormal", NormalArray).Set("uTrMask", MaskArray)
                .Set("uTrPaint", PaintArray).Set("uTrPages", PageTable);
        Material.Set("uTrInfo", new Vector4(N, T, _maskLayers, 1f / (T * Math.Max(1, _maskLayers))));
        UpdateLevels();
        Material.Set("uTrLevel", _levelU, MaxLevels);
    }

    /// <summary>The quadrant grid: (Q + 1)² vertices (a_pos = (gx, skirt flag, gz) in grid units) + a skirt ring; step 2 =
    /// the half-resolution caster. Cells split by <paramref name="split"/> ([wyrdmark-terrain]: the terrain's
    /// <see cref="TerrainData.Split"/>), counter-clockwise from above.</summary>
    private static Mesh BuildGrid(int step, CellSplit split)
    {
        var tri = TerrainCell.Triangles(split);
        int n = Q / step, v = n + 1;
        var verts = new List<float>();
        var idx = new List<ushort>();
        void P(float x, float skirt, float z)
        {
            verts.Add(x);
            verts.Add(skirt);
            verts.Add(z);
            verts.Add(0);
            verts.Add(1);
            verts.Add(0);
            verts.Add(x / Q);
            verts.Add(z / Q);
        }
        for (int j = 0; j <= n; j++)
        for (int i = 0; i <= n; i++)
            P(i * step, 0, j * step);
        for (int j = 0; j < n; j++)
        for (int i = 0; i < n; i++)
        {
            int a = j * v + i, b = a + 1, c = a + v, d = c + 1;
            for (int k = 0; k < 6; k++)
                idx.Add((ushort)(tri[k] switch
                {
                    0 => a,
                    1 => b,
                    2 => c,
                    _ => d
                }));
        }
        // skirt ring: per edge a strip of vertical quads facing outward
        void Edge(Func<int, int> top, Vector2 outward)
        {
            int baseV = verts.Count / 8;
            for (int s = 0; s <= n; s++)
            {
                int t = top(s);
                P(verts[t * 8], 1, verts[t * 8 + 2]);
            }
            for (int s = 0; s < n; s++)
            {
                int t0 = top(s), t1 = top(s + 1), b0 = baseV + s, b1 = baseV + s + 1;
                // pick the winding whose face normal points outward (front faces outward)
                var p0 = new Vector3(verts[t0 * 8], 1, verts[t0 * 8 + 2]);
                var p1 = new Vector3(verts[t1 * 8], 1, verts[t1 * 8 + 2]);
                var p2 = new Vector3(verts[b0 * 8], 0, verts[b0 * 8 + 2]);
                var nrm = Vector3.Cross(p2 - p0, p1 - p0);   // CCW (p0, p2, p1) when this points outward
                bool ccw = nrm.X * outward.X + nrm.Z * outward.Y > 0;
                if (ccw)
                {
                    idx.Add((ushort)t0);
                    idx.Add((ushort)b0);
                    idx.Add((ushort)t1);
                    idx.Add((ushort)t1);
                    idx.Add((ushort)b0);
                    idx.Add((ushort)b1);
                }
                else
                {
                    idx.Add((ushort)t0);
                    idx.Add((ushort)t1);
                    idx.Add((ushort)b0);
                    idx.Add((ushort)t1);
                    idx.Add((ushort)b1);
                    idx.Add((ushort)b0);
                }
            }
        }
        Edge(s => s, new Vector2(0, -1));                 // z = 0
        Edge(s => n * v + s, new Vector2(0, 1));          // z = Q
        Edge(s => s * v, new Vector2(-1, 0));             // x = 0
        Edge(s => s * v + n, new Vector2(1, 0));          // x = Q
        var mesh = new Mesh(verts.ToArray(), idx.ToArray()) { FrustumCulled = false };
        mesh.SetBounds(new Vector3(-1e5f), new Vector3(1e5f));
        return mesh;
    }

    private void AllocInstances(int cap)
    {
        _instCap = cap;
        _mainNode = new float[cap * 4];
        _mainTile = new float[cap * 4];
        _shNode = new float[cap * 4];
        _shTile = new float[cap * 4];
        _shBox = new float[cap * 5];
        _drawNode ??= new SimObject(int.MaxValue - 7919, "terrain.draw");
        if (_main != null)
            _drawNode.RemoveComponent(_main);
        _main = new InstancedMeshComponent(_grid, Material, cap) { FrustumCulled = false, Count = 0, ShadowCount = 0 };
        _mNode = _main.SetInstanceAttribute("aTrNode", 4, _mainNode);
        _mTile = _main.SetInstanceAttribute("aTrTile", 4, _mainTile);
        _drawNode.AddComponent(_main);
        _prevMain = -1;
    }

    /// <summary>[wyrdmark-terrain] A cluster's component at (at least) <paramref name="cap"/> instances: a new one when it outgrew it.</summary>
    private void SizeCluster(Cluster c, int cap)
    {
        if (c.Comp != null && c.Cap >= cap)
            return;
        int nc = Math.Max(64, c.Cap);
        while (nc < cap)
            nc *= 2;
        if (c.Comp != null)
            _drawNode!.RemoveComponent(c.Comp);
        c.Full ??= BuildGrid(1, Data.Split);
        c.Half ??= BuildGrid(2, Data.Split);
        var node = new float[nc * 4];
        var tile = new float[nc * 4];
        Array.Copy(c.Node, node, Math.Min(c.Node.Length, node.Length));
        Array.Copy(c.Tile, tile, Math.Min(c.Tile.Length, tile.Length));
        c.Node = node;
        c.Tile = tile;
        c.Cap = nc;
        c.PrevN = -1;
        c.Comp = new InstancedMeshComponent(c.Full, Material, nc) { Count = 0, ShadowCount = 0, FrustumCulled = true };
        c.NodeAttr = c.Comp.SetInstanceAttribute("aTrNode", 4, c.Node);
        c.TileAttr = c.Comp.SetInstanceAttribute("aTrTile", 4, c.Tile);
        _drawNode!.AddComponent(c.Comp);
    }

    public override void SetOwner(SimObject owner)
    {
        base.SetOwner(owner);
        EnsureGpu();
        if (_drawNode != null && _drawNode.Parent == null)
            owner.AddChild(_drawNode);
    }

    private void UpdateLevels()
    {
        float prev = 0f;
        for (int l = 0; l < MaxLevels; l++)
        {
            float r = LodRatio * NodeSize(Math.Min(l, Levels - 1));
            if (l >= Levels - 1)
                r = float.MaxValue;
            _range[l] = r;
            float end = l >= Levels - 1 ? 1e30f : r * 0.95f, start = l >= Levels - 1 ? 1e30f : prev + (end - prev) * MorphStart;
            float sp = Spacing(Math.Min(l, Levels - 1));
            _levelU[l] = new Vector4(start, 1f / MathF.Max(end - start, 1e-3f), sp, MathF.Max(1f, NodeSize(Math.Min(l, Levels - 1)) * 0.06f));
            prev = r;
        }
    }

    // ── per frame ───────────────────────────────────────────────────────────────────────────────────────────────────
    public override void Update(double deltaTime)
    {
        if (!_gpuReady)
            EnsureGpu();
        if (_threads.Length == 0 && JobRunner == null)
            StartWorkers();
        var cam = Camera ?? _owner?.Scene?.World?.Camera;
        if (cam == null)
            return;
        _frame++;
        Data.Tick();
        long t0 = Stopwatch.GetTimestamp();
        ApplyEdits();
        Stats.EditMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        long t1 = Stopwatch.GetTimestamp();
        Upload();
        Stats.UploadMs = Stopwatch.GetElapsedTime(t1).TotalMilliseconds;
        long t2 = Stopwatch.GetTimestamp();
        if (!FreezeLod)
            Select(cam);
        Push();
        Selected?.Invoke();   // [wyrdmark-perf-render]
        Stats.SelectMs = Stopwatch.GetElapsedTime(t2).TotalMilliseconds;
        if ((_frame & 31) == 0 || _freeSlots.Count < 16)
            Evict();
        Material.Set("uTrDebug", (float)DebugView);
        if (Engine.Benchmarking)
        {
            Engine.BenchSections["terrainMs"] = Stats.SelectMs + Stats.UploadMs + Stats.EditMs;
            Engine.BenchSections["terrainSelect"] = Stats.SelectMs;
            Engine.BenchSections["terrainUpload"] = Stats.UploadMs;
            Engine.BenchSections["terrainUploads"] = Stats.Uploaded;
            Engine.BenchSections["terrainInst"] = Stats.MainInstances;
            Engine.BenchSections["terrainKTris"] = Stats.MainTriangles / 1000.0;
            Engine.BenchSections["terrainClusters"] = Stats.ShadowClusters;   // [wyrdmark-terrain]
        }
    }

    /// <summary>Generate and upload everything the view from <paramref name="cam"/> needs now (loading screens, teleports):
    /// selection + generation on every worker until nothing is missing or <paramref name="timeoutMs"/> passes.</summary>
    public bool Warm(Camera cam, int timeoutMs = 20000)
    {
        EnsureGpu();
        StartWorkers();
        var sw = Stopwatch.StartNew();
        int saveUp = UploadsPerFrame;
        double saveMs = UploadBudgetMs;
        UploadsPerFrame = int.MaxValue / 2;
        UploadBudgetMs = 1e9;
        try
        {
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                _frame++;
                Upload();
                Select(cam);
                bool busy = Stats.Requests > 0 || _done.Count > 0 || AnyGenerating();
                if (!busy)
                    break;
                Thread.Sleep(2);
            }
            Push();
        }
        finally { UploadsPerFrame = saveUp; UploadBudgetMs = saveMs; }
        return Stats.Requests == 0;
    }
    private bool AnyGenerating()
    {
        foreach (var t in _tiles.Values)
        if (t.State is 1 or 2 or 3)
            return true;
        return false;
    }
    /// <summary>True when nothing is queued, generating or waiting for upload.</summary>
    public bool Settled => Stats.Requests == 0 && _done.IsEmpty && !AnyGenerating() && _regen.Count == 0;

    // ── selection (CDLOD) ───────────────────────────────────────────────────────────────────────────────────────────
    private void Select(Camera cam)
    {
        UpdateLevels();
        _eye = cam.Position;
        int vw = Gfx.WindowWidth, vh = Gfx.WindowHeight;
        Matrix4x4 proj = vw > 0 && vh > 0 ? cam.ProjectionMatrix(vw, vh) : cam.ProjectionMatrix((int)(1000 * FallbackAspect), 1000);
        _frustum = new Frustum(cam.ViewMatrix * proj);
        var env = _owner?.Scene?.World?.Environment;
        float sd = ShadowDistance;
        if (sd < 0)
        {
            var sh = env?.Shadows;
            sd = sh == null || !sh.Enabled ? 0f : (sh.Cascades > 0 ? sh.MaxDistance : sh.Distance * 2f) * 1.25f + 50f;
        }
        _shadowDist = sd;
        _nMain = 0;
        _nShadow = 0;
        _nV = 0;
        Array.Clear(_levelFeatures);
        Array.Clear(Stats.DrawnMaskMax);
        Stats.DrawnHeightMax = float.MinValue;   // [wyrdmark-perf-render] (Emit folds the drawn tiles in)
        Array.Clear(Stats.PerLevel);
        _queue.Clear();
        int top = Levels - 1, topSize = NodeSize(top);
        for (int rz = _rootZ0; rz <= _rootZ1; rz++)
            for (int rx = _rootX0; rx <= _rootX1; rx++)
            {
                float x0 = rx * topSize, z0 = rz * topSize;
                if (BoxDist2D(x0, z0, topSize) > ViewDistance)
                    continue;
                var t = Get(top, rx, rz);
                t.LastUsed = _frame;
                if (!t.Resident)
                {
                    Want(t, 0f);
                    continue;
                }
                Visit(t, t.Slot);
            }
        Stats.MainInstances = _nMain;
        Stats.ShadowInstances = _nShadow;
        int triFull = Q * Q * 2 + 4 * Q * 2, triHalf = (Q / 2) * (Q / 2) * 2 + 4 * (Q / 2) * 2;
        Stats.MainTriangles = (long)_nMain * triFull;
        Stats.ShadowTriangles = (long)_nShadow * (CoarseFarShadows ? triHalf : triFull);
        // hand the wanted-but-missing tiles to the workers (priority: coarse and near first)
        _queue.Sort(_byPriority);
        // tiles to regenerate in place (after edits were loaded) go after the wanted ones, a batch per frame
        for (int i = _regen.Count - 1, n = 0; i >= 0 && n < 64; i--)
        {
            var r = _regen[i];
            if (r.State == 0 && r.Resident)
            {
                r.Priority = 1e6f;
                _queue.Add(r);
                n++;
            }
            else if (!r.Resident)
            {
                r.Regen = false;
                _regen.RemoveAt(i);
            }
        }
        lock (_qlock)
        {
            for (int i = _sharedNext; i < _shared.Count; i++)
            if (_shared[i].State == 1)
                _shared[i].State = 0;   // not taken: idle again (re-queued below if still wanted)
            _shared.Clear();
            _sharedNext = 0;
            foreach (var t in _queue)
            {
                if (t.State == 0)
                {
                    t.State = 1;
                    _shared.Add(t);
                }
            }
        }
        Stats.Requests = _shared.Count;
        int pend = 0;
        foreach (var t in _tiles.Values)
        if (t.State is 1 or 2 or 3)
            pend++;
        Stats.Pending = pend;
        Dispatch();
    }

    private static readonly Comparison<Tile> _byPriority = static (a, b) => a.Priority.CompareTo(b.Priority);
    private Tile Get(int level, int ix, int iz)
    {
        long k = KeyOf(level, ix, iz);
        if (!_tiles.TryGetValue(k, out var t))
        {
            t = new Tile(k, level, ix, iz);
            _tiles[k] = t;
        }
        return t;
    }
    private Tile Link(Tile parent, int q, int ix, int iz)
    {
        var c = Get(parent.Level - 1, ix, iz);
        parent.SetKid(q, c);
        c.Parent = parent;
        return c;
    }
    private void Forget(Tile t)
    {
        _tiles.Remove(t.Key);
        if (t.Parent is { } p)
        {
            for (int q = 0; q < 4; q++)
            if (ReferenceEquals(p.Kid(q), t))
                p.SetKid(q, null);
            t.Parent = null;
        }
        for (int q = 0; q < 4; q++)
        if (t.Kid(q) is { } k)
        {
            k.Parent = null;
            t.SetKid(q, null);
        }
    }
    private Tile? Find(int level, int ix, int iz) => _tiles.TryGetValue(KeyOf(level, ix, iz), out var t) ? t : null;

    private void Want(Tile t, float priority)
    {
        t.LastUsed = _frame;
        if (t.State is 0 or 1 && !t.Regen)
        {
            t.Priority = priority;
            _queue.Add(t);
        }
    }

    private float BoxDist2D(float x0, float z0, float size)
    {
        float dx = MathF.Max(MathF.Max(x0 - _eye.X, 0f), _eye.X - (x0 + size));
        float dz = MathF.Max(MathF.Max(z0 - _eye.Z, 0f), _eye.Z - (z0 + size));
        return MathF.Sqrt(dx * dx + dz * dz);
    }
    private float BoxDist(float x0, float z0, float size, float y0, float y1)
    {
        float dx = MathF.Max(MathF.Max(x0 - _eye.X, 0f), _eye.X - (x0 + size));
        float dz = MathF.Max(MathF.Max(z0 - _eye.Z, 0f), _eye.Z - (z0 + size));
        float dy = MathF.Max(MathF.Max(y0 - _eye.Y, 0f), _eye.Y - y1);
        return MathF.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private void Visit(Tile t, int parentSlot)
    {
        int L = t.Level, S = NodeSize(L);
        float x0 = t.Ix * S, z0 = t.Iz * S;
        var box = new Bounds(new Vector3(x0, t.Min, z0), new Vector3(x0 + S, t.Max, z0 + S));
        float d = BoxDist(x0, z0, S, t.Min, t.Max);
        if (d > ViewDistance)
            return;
        bool inView = !Cull || _frustum.Intersects(box), inShadow = d <= _shadowDist;
        t.LastUsed = _frame;
        if (L == 0)
        {
            if (!(inView || inShadow))
                return;
            int hq = S / 2;
            for (int q = 0; q < 4; q++)
            {
                float qx = x0 + (q & 1) * hq, qz = z0 + (q >> 1) * hq;
                bool qv = inView && (!Cull || _frustum.Intersects(new Bounds(new Vector3(qx, t.Min, qz), new Vector3(qx + hq, t.Max, qz + hq))));
                bool qs = inShadow && BoxDist(qx, qz, hq, t.Min, t.Max) <= _shadowDist;
                if (qv || qs)
                    Emit(t, q, parentSlot, qv, qs);
            }
            return;
        }
        int h = S / 2;
        float rc = _range[L - 1];
        // children nearest first (front-to-back draws): the eye's quadrant, its two neighbours, the opposite one
        float cx = x0 + h, cz = z0 + h;
        int first = (_eye.X >= cx ? 1 : 0) | (_eye.Z >= cz ? 2 : 0);
        float margin = Spacing(L) * 2f;
        for (int oi = 0; oi < 4; oi++)
        {
            int q = first ^ oi;   // (no shared order array: Visit recurses)
            int cix = t.Ix * 2 + (q & 1), ciz = t.Iz * 2 + (q >> 1);
            var c = t.Kid(q);
            float cy0 = c is { Resident: true } ? c.Min : t.Min - margin, cy1 = c is { Resident: true } ? c.Max : t.Max + margin;
            float cxx = cix * h, czz = ciz * h;
            float cd = BoxDist(cxx, czz, h, cy0, cy1);
            if (cd <= rc)
            {
                c ??= Link(t, q, cix, ciz);
                c.LastUsed = _frame;
                if (c.Resident)
                {
                    Visit(c, t.Slot);
                    continue;
                }
                Want(c, cd / h);
            }
            else if (cd <= rc * PrefetchScale && (inView || inShadow || cd <= rc * 1.1f))
            {
                c ??= Link(t, q, cix, ciz);
                c.LastUsed = _frame;
                if (!c.Resident)
                    Want(c, 1000f + cd / h);
            }
            if (!(inView || inShadow))
                continue;
            // the quadrant at this level: in view? (its own box, the node's height range)
            var qb = new Bounds(new Vector3(cxx, t.Min, czz), new Vector3(cxx + h, t.Max, czz + h));
            bool qv = inView && (!Cull || _frustum.Intersects(qb)), qs = inShadow && cd <= _shadowDist;
            if (qv || qs)
                Emit(t, q, parentSlot, qv, qs);
        }
    }

    private void Emit(Tile t, int q, int parentSlot, bool main, bool shadow)
    {
        if (_nMain + _nV >= _instCap || _nShadow >= _instCap)
        {
            GrowInstances();
            if (_nMain + _nV >= _instCap || _nShadow >= _instCap)
                return;
        }
        int S = NodeSize(t.Level);
        float x0 = t.Ix * S, z0 = t.Iz * S, sp = Spacing(t.Level);
        float ox = (q & 1) * Q, oz = (q >> 1) * Q;
        float ps = parentSlot < 0 ? t.Slot : parentSlot;
        if (main)
        {
            var pt = parentSlot >= 0 ? _slotTile[parentSlot] : null;
            Fold(t);
            if (pt != null && !ReferenceEquals(pt, t))
                Fold(pt);   // [wyrdmark-perf-render]
            // [wyrdmark-perf-render] a tile (and the tile it morphs to) inside the variant's features: the variant's draw
            int tf = 0;
            if (FeatureOf != null)
            {
                tf = FeatureOf(t.MaskMax, t.Max) | (pt != null ? FeatureOf(pt.MaskMax, pt.Max) : 0);
                _levelFeatures[Math.Min(t.Level, 15)] |= tf;
            }
            if (_vOn && (tf & ~_vFeatures) == 0 && _nV < _vNode.Length / 4)
            {
                int ov = _nV * 4;
                _vNode[ov] = x0;
                _vNode[ov + 1] = z0;
                _vNode[ov + 2] = sp;
                _vNode[ov + 3] = t.Level;
                _vTile[ov] = t.Slot;
                _vTile[ov + 1] = ps;
                _vTile[ov + 2] = ox;
                _vTile[ov + 3] = oz;
                _nV++;
                Stats.PerLevel[t.Level]++;
            }
            else
            {
                int o = _nMain * 4;
                _mainNode[o] = x0;
                _mainNode[o + 1] = z0;
                _mainNode[o + 2] = sp;
                _mainNode[o + 3] = t.Level;
                _mainTile[o] = t.Slot;
                _mainTile[o + 1] = ps;
                _mainTile[o + 2] = ox;
                _mainTile[o + 3] = oz;
                _nMain++;
                Stats.PerLevel[t.Level]++;
            }
        }
        if (shadow)
        {
            int o = _nShadow * 4;
            _shNode[o] = x0;
            _shNode[o + 1] = z0;
            _shNode[o + 2] = sp;
            _shNode[o + 3] = t.Level;
            _shTile[o] = t.Slot;
            _shTile[o + 1] = ps;
            _shTile[o + 2] = ox;
            _shTile[o + 3] = oz;
            int b = _nShadow * 5;   // [wyrdmark-terrain] the quadrant's world box (skirts hang below the tile's lowest height)
            _shBox[b] = x0 + ox * sp;
            _shBox[b + 1] = z0 + oz * sp;
            _shBox[b + 2] = Q * sp;
            _shBox[b + 3] = t.Min - _levelU[Math.Min(t.Level, MaxLevels - 1)].W;
            _shBox[b + 4] = t.Max;
            _nShadow++;
        }
    }
    /// <summary>[wyrdmark-perf-render] A drawn tile's bounds into <see cref="TerrainStats.DrawnMaskMax"/> / DrawnHeightMax.</summary>
    private void Fold(Tile t)
    {
        var d = Stats.DrawnMaskMax;
        var m = t.MaskMax;
        for (int c = 0; c < d.Length; c++)
        if (m[c] > d[c])
            d[c] = m[c];
        if (t.Max > Stats.DrawnHeightMax)
            Stats.DrawnHeightMax = t.Max;
    }
    private void GrowInstances()
    {
        if (_instCap >= 16384)
            return;
        var a = _mainNode;
        var b = _mainTile;
        var c = _shNode;
        var d = _shTile;
        var e = _shBox;
        AllocInstances(_instCap * 2);
        Array.Copy(a, _mainNode, a.Length);
        Array.Copy(b, _mainTile, b.Length);
        Array.Copy(c, _shNode, c.Length);
        Array.Copy(d, _shTile, d.Length);
        Array.Copy(e, _shBox, e.Length);
        if (_mainV != null)
        {
            var vn = _vNode;
            var vt = _vTile;
            AllocVariant(_instCap);
            Array.Copy(vn, _vNode, vn.Length);
            Array.Copy(vt, _vTile, vt.Length);
        }   // [wyrdmark-perf-render]
    }

    private void Push()
    {
        Material.Set("uTrEye", new Vector4(_eye, 0f));
        if (_nMain != _prevMain || !Same(_mNode, _mainNode, _nMain) || !Same(_mTile, _mainTile, _nMain))
        {
            _mNode.MarkDirty();
            _mTile.MarkDirty();
            _main.Count = _nMain;
            _prevMain = _nMain;
            _main.MarkMatricesDirty();
            SnapPrev(0);
        }
        _main.ShadowCount = 0;
        if (_mainV != null)   // [wyrdmark-perf-render] the variant's draw
        {
            int nv = _vOn ? _nV : 0;
            if (nv != _prevV || !Same(_vNodeA!, _vNode, nv) || !Same(_vTileA!, _vTile, nv))
            {
                _vNodeA!.MarkDirty();
                _vTileA!.MarkDirty();
                _mainV.Count = nv;
                _prevV = nv;
                _mainV.MarkMatricesDirty();
            }
            _mainV.ShadowCount = 0;
        }
        PushClusters();
    }

    /// <summary>[wyrdmark-terrain] The shadow casters by world cell (<see cref="ShadowClusterSize"/>): each cell keeps its cluster
    /// while it has casters (unchanged streams are not uploaded again), with the union of its quadrants' boxes as bounds.</summary>
    private void PushClusters()
    {
        foreach (var c in _clusters)
        {
            c.N = 0;
            c.Live = false;
            c.Lo = new Vector3(float.MaxValue);
            c.Hi = new Vector3(float.MinValue);
        }
        float cell = ShadowClusterSize;
        bool one = cell <= 0f;
        int nShadow = _nShadow;
        for (int i = 0; i < nShadow; i++)
        {
            int b = i * 5;
            float x0 = _shBox[b], z0 = _shBox[b + 1], sz = _shBox[b + 2];
            long key = one ? 0L : ((long)(int)MathF.Floor((x0 + sz * 0.5f) / cell) << 32) ^ (uint)(int)MathF.Floor((z0 + sz * 0.5f) / cell);
            if (!_clusterOf.TryGetValue(key, out var c))
            {
                c = null;
                foreach (var f in _clusters)
                if (!f.Live && f.N == 0 && !_clusterOf.ContainsKey(f.Key))
                {
                    c = f;
                    break;
                }
                if (c == null)
                {
                    c = new Cluster();
                    _clusters.Add(c);
                }
                c.Key = key;
                c.PrevN = -1;
                _clusterOf[key] = c;
                c.Lo = new Vector3(float.MaxValue);
                c.Hi = new Vector3(float.MinValue);
            }
            c.Live = true;
            if (c.N >= c.Cap)
                SizeCluster(c, c.N + 1);
            int o = c.N * 4, s = i * 4;
            c.Node[o] = _shNode[s];
            c.Node[o + 1] = _shNode[s + 1];
            c.Node[o + 2] = _shNode[s + 2];
            c.Node[o + 3] = _shNode[s + 3];
            c.Tile[o] = _shTile[s];
            c.Tile[o + 1] = _shTile[s + 1];
            c.Tile[o + 2] = _shTile[s + 2];
            c.Tile[o + 3] = _shTile[s + 3];
            c.Lo = Vector3.Min(c.Lo, new Vector3(x0, _shBox[b + 3], z0));
            c.Hi = Vector3.Max(c.Hi, new Vector3(x0 + sz, _shBox[b + 4], z0 + sz));
            c.N++;
        }
        // cells without casters this frame free their cluster (reused by the next new cell)
        _clusterGone.Clear();
        foreach (var (k, c) in _clusterOf)
        if (!c.Live)
            _clusterGone.Add(k);
        foreach (var k in _clusterGone)
            _clusterOf.Remove(k);
        Stats.ShadowClusters = _clusterOf.Count;
        foreach (var c in _clusters)
        {
            if (c.Comp == null)
                SizeCluster(c, 64);
            var comp = c.Comp!;
            if (c.N != c.PrevN || !c.Node.AsSpan(0, c.N * 4).SequenceEqual(c.PrevNode.AsSpan(0, Math.Min(c.PrevNode.Length, c.N * 4)))
                || !c.Tile.AsSpan(0, c.N * 4).SequenceEqual(c.PrevTile.AsSpan(0, Math.Min(c.PrevTile.Length, c.N * 4))))
            {
                c.NodeAttr.MarkDirty();
                c.TileAttr.MarkDirty();
                comp.ShadowCount = c.N;
                comp.MarkMatricesDirty();
                c.PrevN = c.N;
                if (c.PrevNode.Length < c.Node.Length)
                {
                    c.PrevNode = new float[c.Node.Length];
                    c.PrevTile = new float[c.Tile.Length];
                }
                Array.Copy(c.Node, c.PrevNode, c.N * 4);
                Array.Copy(c.Tile, c.PrevTile, c.N * 4);
            }
            comp.Count = 0;
            comp.FrustumCulled = true;
            comp.CullBounds = c.N > 0 ? new Bounds(c.Lo, c.Hi) : null;
            var sm = CoarseFarShadows ? c.Half : null;
            if (!ReferenceEquals(comp.ShadowMesh, sm))
            {
                comp.ShadowMesh = sm;
                comp.ShadowMeshFromCascade = 1;
            }
        }
    }
    // last uploaded instance data (to skip re-uploads of an unchanged selection)
    private float[] _pm0 = Array.Empty<float>(), _pm1 = Array.Empty<float>();
    private bool Same(MeshAttribute a, float[] cur, int n)
    {
        var prev = ReferenceEquals(a, _mNode) ? _pm0 : _pm1;
        if (prev.Length < n * 4)
            return false;
        return cur.AsSpan(0, n * 4).SequenceEqual(prev.AsSpan(0, n * 4));
    }
    private void SnapPrev(int which)
    {
        Snap(ref _pm0, _mainNode, _nMain);
        Snap(ref _pm1, _mainTile, _nMain);
        static void Snap(ref float[] dst, float[] src, int n)
        {
            if (dst.Length < src.Length)
                dst = new float[src.Length];
            Array.Copy(src, dst, n * 4);
        }
    }

    // ── generation (worker threads) ─────────────────────────────────────────────────────────────────────────────────
    /// <summary>Host job system for tile generation (null = the terrain's own <see cref="WorkerCount"/> threads). Called on the
    /// main thread with a work item to run once on a worker at streaming priority — e.g. the engine's Jobs v2:
    /// <c>terrain.JobRunner = (work, state) =&gt; Jobs.Run(work, state, priority: JobPriority.Low);</c>. Each item pulls the most
    /// important queued tile when it starts (so priorities stay current), at most <see cref="WorkerCount"/> in flight.</summary>
    public Action<Action<object?>, object?>? JobRunner;
    private int _inFlight;
    private static readonly Action<object?> _pullOne = static s => ((TerrainComponent)s!).PullOne();
    [ThreadStatic] private static byte[]? _raw;
    private void PullOne()
    {
        try
        {
            var t = Take();
            if (t != null)
                Run(t, ref _raw);
        }
        finally { Interlocked.Decrement(ref _inFlight); }
    }
    private void Dispatch()
    {
        if (JobRunner == null)
        {
            if (_shared.Count > 0)
                _work.Release(Math.Min(_shared.Count, WorkerCount));
            return;
        }
        int queued;
        lock (_qlock)
            queued = _shared.Count - _sharedNext;
        while (queued-- > 0 && Volatile.Read(ref _inFlight) < WorkerCount)
        {
            Interlocked.Increment(ref _inFlight);
            JobRunner(_pullOne, this);
        }
    }
    private Tile? Take()
    {
        lock (_qlock)
        {
            while (_sharedNext < _shared.Count)
            {
                var c = _shared[_sharedNext++];
                if (c.State == 1)
                {
                    c.State = 2;
                    return c;
                }
            }
        }
        return null;
    }
    private void Run(Tile t, ref byte[]? raw)
    {
        raw ??= Array.Empty<byte>();
        try
        {
            Generate(t, ref raw);
            _done.Enqueue(t);
        }
        catch (Exception e) { Console.Error.WriteLine($"[terrain] tile L{t.Level} ({t.Ix},{t.Iz}) failed: {e}"); t.State = 0; }
    }

    private void WorkerLoop()
    {
        ThreadQos.Set(QosClass.Utility);
        byte[]? raw = null;
        while (!_stop)
        {
            var t = Take();
            if (t == null)
            {
                _work.Wait(50);
                continue;
            }
            Run(t, ref raw);
        }
    }

    private void Generate(Tile t, ref byte[] raw)
    {
        long t0 = Stopwatch.GetTimestamp();
        t.NewDataVersion = Data.Edits.Version;   // (read before sampling: edits after it arrive as events, or mark it stale)
        int S = NodeSize(t.Level);
        float sp = Spacing(t.Level);
        var grid = new TerrainGrid((double)t.Ix * S - sp, (double)t.Iz * S - sp, sp, T, T);
        var h = _poolH.TryTake(out var ph) ? ph : new float[T * T];
        int K = _maskLayers;
        if (K > 0)
        {
            if (raw.Length < T * T * K * 4)
                raw = new byte[T * T * K * 4];
            Data.Sample(grid, h, raw.AsSpan(0, T * T * K * 4));
            var m = _poolM.TryTake(out var pm) ? pm : new byte[T * K * T * 4];
            // per-sample interleaved → K tiles side by side per row
            int W = T * K;
            for (int j = 0; j < T; j++)
                for (int k = 0; k < K; k++)
                {
                    var src = raw.AsSpan(((j * T) * K + k) * 4);
                    var dst = m.AsSpan((j * W + k * T) * 4, T * 4);
                    for (int i = 0; i < T; i++)
                    {
                        int s = i * K * 4;
                        dst[i * 4] = src[s];
                        dst[i * 4 + 1] = src[s + 1];
                        dst[i * 4 + 2] = src[s + 2];
                        dst[i * 4 + 3] = src[s + 3];
                    }
                }
            t.NewMasks = m;
            // [wyrdmark-perf-render] the largest byte per channel (TerrainStats.DrawnMaskMax)
            var mx = t.NewMaskMax;
            Array.Clear(mx);
            int nb = Math.Min(K * 4, mx.Length), nraw = T * T * K * 4;
            for (int o = 0; o < nraw; o += K * 4)
                for (int c = 0; c < nb; c++)
                {
                    byte b = raw[o + c];
                    if (b > mx[c])
                        mx[c] = b;
                }
        }
        else
            Data.Sample(grid, h, Span<byte>.Empty);
        var n = _poolN.TryTake(out var pn) ? pn : new Half[T * T * 2];
        Normals(h, n, sp, 0, 0, T - 1, T - 1);
        float lo = float.MaxValue, hi = float.MinValue;
        for (int i = 0; i < h.Length; i++)
        {
            float v = h[i];
            if (v < lo)
                lo = v;
            if (v > hi)
                hi = v;
        }
        t.NewHeights = h;
        t.NewNormals = n;
        t.NewMin = lo;
        t.NewMax = hi;
        t.Ms = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        Interlocked.Add(ref _genTicks, Stopwatch.GetTimestamp() - t0);
        Interlocked.Increment(ref _genCount);
        t.State = 3;
    }

    /// <summary>Normals (x, z as halves) of texels [i0..i1] × [j0..j1] of a T × T height tile with vertex spacing sp.</summary>
    private static void Normals(float[] h, Half[] n, float sp, int i0, int j0, int i1, int j1)
    {
        for (int j = j0; j <= j1; j++)
        {
            int jm = Math.Max(j - 1, 0), jp = Math.Min(j + 1, T - 1);
            for (int i = i0; i <= i1; i++)
            {
                int im = Math.Max(i - 1, 0), ip = Math.Min(i + 1, T - 1);
                float sx = (h[j * T + ip] - h[j * T + im]) / ((ip - im) * sp);
                float sz = (h[jp * T + i] - h[jm * T + i]) / ((jp - jm) * sp);
                float inv = 1f / MathF.Sqrt(sx * sx + 1f + sz * sz);
                int o = (j * T + i) * 2;
                n[o] = (Half)(-sx * inv);
                n[o + 1] = (Half)(-sz * inv);
            }
        }
    }

    // ── upload (main thread) ────────────────────────────────────────────────────────────────────────────────────────
    private void Upload()
    {
        Stats.Uploaded = 0;
        long t0 = Stopwatch.GetTimestamp();
        while (Stats.Uploaded < UploadsPerFrame && _done.TryPeek(out _))
        {
            if (Stopwatch.GetElapsedTime(t0).TotalMilliseconds > UploadBudgetMs && Stats.Uploaded > 0)
                break;
            if (!_done.TryDequeue(out var t))
                break;
            if (t.Stale || !_tiles.ContainsKey(t.Key))
            {
                t.Stale = false;
                Recycle(t);
                t.State = 0;
                continue;
            }   // an edit raced it: generate again
            if (t.Slot < 0)
            {
                if (_freeSlots.Count == 0)
                    Evict(force: true);
                if (_freeSlots.Count == 0)
                {
                    Recycle(t);
                    t.State = 0;
                    continue;
                }
                t.Slot = _freeSlots.Pop();
                _slotTile[t.Slot] = t;
            }
            HeightArray.UpdateLayer(t.Slot, 0, 0, T, T, t.NewHeights, regenerateMipmaps: false);
            NormalArray.UpdateLayerHalf(t.Slot, 0, 0, T, T, t.NewNormals);
            if (_maskLayers > 0 && t.NewMasks != null)
                MaskArray.UpdateLayerBytes(t.Slot, 0, 0, T * _maskLayers, T, t.NewMasks, regenerateMipmaps: false);
            if (t.Heights != null)
                _poolH.Add(t.Heights);
            t.Heights = t.NewHeights;
            t.Min = t.NewMin;
            t.Max = t.NewMax;
            t.NewHeights = null;
            t.DataVersion = t.NewDataVersion;
            Array.Copy(t.NewMaskMax, t.MaskMax, t.MaskMax.Length);   // [wyrdmark-perf-render]
            if (t.NewNormals != null)
            {
                _poolN.Add(t.NewNormals);
                t.NewNormals = null;
            }
            if (t.NewMasks != null)
            {
                _poolM.Add(t.NewMasks);
                t.NewMasks = null;
            }
            if (t.Regen)
            {
                t.Regen = false;
                _regen.Remove(t);
            }
            t.Resident = true;
            t.State = 0;
            t.LastUsed = _frame;
            Stats.Uploaded++;
            Stats.Generated++;
        }
        Stats.Resident = Capacity - _freeSlots.Count;
        Stats.TileMs = _genCount == 0 ? 0 : (double)_genTicks / _genCount / Stopwatch.Frequency * 1000.0;
    }
    private void Recycle(Tile t)
    {
        if (t.NewNormals != null)
        {
            _poolN.Add(t.NewNormals);
            t.NewNormals = null;
        }
        if (t.NewMasks != null)
        {
            _poolM.Add(t.NewMasks);
            t.NewMasks = null;
        }
        if (t.NewHeights != null)
        {
            _poolH.Add(t.NewHeights);
            t.NewHeights = null;
        }
    }
    private TerrainRect TileRect(Tile t)
    {
        int S = NodeSize(t.Level);
        int sp = Math.Max(1, (int)Spacing(t.Level));
        return new TerrainRect(t.Ix * S - sp, t.Iz * S - sp, t.Ix * S + S + sp, t.Iz * S + S + sp);
    }

    // ── eviction ────────────────────────────────────────────────────────────────────────────────────────────────────
    private Tile[] _evict = Array.Empty<Tile>();
    private void Evict(bool force = false)
    {
        int want = Math.Max(32, Capacity / 16);
        if (!force && _freeSlots.Count >= want)
        {
            TrimIdle();
            return;
        }
        int n = 0;
        if (_evict.Length < _tiles.Count)
            _evict = new Tile[_tiles.Count * 2];
        int top = Levels - 1;
        foreach (var t in _tiles.Values)
            if (t.Resident && t.State == 0 && t.LastUsed < _frame - 2 && t.Level != top)
                _evict[n++] = t;
        if (n == 0)
            return;
        Array.Sort(_evict, 0, n, LruCmp.I);
        int free = Math.Min(n, want - _freeSlots.Count + 8);
        for (int i = 0; i < free; i++)
        {
            var t = _evict[i];
            _slotTile[t.Slot] = null;
            _freeSlots.Push(t.Slot);
            t.Slot = -1;
            if (t.Heights != null)
            {
                _poolH.Add(t.Heights);
                t.Heights = null;
            }
            t.Resident = false;
            t.State = 0;
            if (t.Regen)
            {
                t.Regen = false;
                _regen.Remove(t);
            }
            Forget(t);
            Stats.Evicted++;
        }
        Array.Clear(_evict, 0, n);
    }
    private sealed class LruCmp : IComparer<Tile>
    {
        public static readonly LruCmp I = new();
        public int Compare(Tile? a, Tile? b) => a!.LastUsed != b!.LastUsed ? a.LastUsed.CompareTo(b.LastUsed) : a.Level.CompareTo(b.Level);   // oldest, finest first
    }
    private readonly List<long> _drop = new();
    /// <summary>Forget idle tile records that were never generated (requests the camera left behind).</summary>
    private void TrimIdle()
    {
        if (_tiles.Count < Capacity * 2)
            return;
        _drop.Clear();
        foreach (var t in _tiles.Values)
        if (t.State == 0 && !t.Resident && t.LastUsed < _frame - 120)
            _drop.Add(t.Key);
        foreach (var k in _drop)
        if (_tiles.TryGetValue(k, out var t))
            Forget(t);
    }

    // ── edits: in place, every resident tile at every level ─────────────────────────────────────────────────────────
    /// <summary>Apply the edits made since the last frame now (they are applied at the start of the next Update
    /// otherwise): every resident tile's CPU copy and GPU layers.</summary>
    public void ApplyPendingEdits()
    {
        if (_gpuReady)
            ApplyEdits();
    }

    private void ApplyEdits()
    {
        while (_edits.TryDequeue(out var e))
        {
            Stats.EditRefreshes++;
            bool whole = e.Rect.X0 <= int.MinValue / 8;
            if (whole)
            {
                // a load / clear: regenerate every tile in place (the old data stays drawn until the new arrives)
                foreach (var t in _tiles.Values)
                {
                    if (t.State is 2 or 3)
                        t.Stale = true;
                    if (t.Resident && !t.Regen)
                    {
                        t.Regen = true;
                        _regen.Add(t);
                    }
                }
                BuildPaint(initial: false);
                continue;
            }
            // tiles in flight: regenerate when they arrive
            foreach (var t in _tiles.Values)
            {
                if (t.State is not (2 or 3))
                    continue;
                var r = TileRect(t);
                if (r.Overlaps(e.Rect.X0, e.Rect.Z0, e.Rect.X1, e.Rect.Z1))
                    t.Stale = true;
            }
            if (e.HeightDiff != null)
                RefreshHeights(e);
            if (e.Paint)
                RefreshPaint(e.Rect);
        }
    }
    private readonly List<Tile> _regen = new();

    private void RefreshHeights(TerrainEditEvent e)
    {
        var r = e.Rect;
        foreach (var t in _tiles.Values)
        {
            if (!t.Resident || t.Heights == null || t.DataVersion >= e.Version)
                continue;   // (generated after this edit: already in)
            int S = NodeSize(t.Level), sp = (int)Spacing(t.Level);
            if (sp < 1)
                sp = 1;
            int ox = t.Ix * S - sp, oz = t.Iz * S - sp;            // world of texel (0, 0)
            if (ox > r.X1 || oz > r.Z1 || ox + (T - 1) * sp < r.X0 || oz + (T - 1) * sp < r.Z0)
                continue;
            // texel range touching the rect
            int i0 = Math.Max(0, (r.X0 - ox + sp - 1) / sp), i1 = Math.Min(T - 1, (r.X1 - ox) / sp);
            int j0 = Math.Max(0, (r.Z0 - oz + sp - 1) / sp), j1 = Math.Min(T - 1, (r.Z1 - oz) / sp);
            if (i0 > i1 || j0 > j1)
                continue;
            // copy-on-write: a reader (Visit / queries) never sees half an edit
            var h = (float[])t.Heights.Clone();
            bool any = false;
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    float d = e.DiffAt(ox + i * sp, oz + j * sp);
                    if (d != 0)
                    {
                        h[j * T + i] += d;
                        any = true;
                    }
                }
            if (!any)
                continue;
            t.Heights = h;
            t.DataVersion = e.Version;
            float lo = float.MaxValue, hi = float.MinValue;   // exact bounds (as a fresh generation has them: same LOD choices)
            for (int k = 0; k < h.Length; k++)
            {
                float v = h[k];
                if (v < lo)
                    lo = v;
                if (v > hi)
                    hi = v;
            }
            t.Min = lo;
            t.Max = hi;
            // upload the changed heights and the normals around them (one texel more each way)
            int w = i1 - i0 + 1, hh = j1 - j0 + 1;
            var tight = _scratchF.AsSpan(0, w * hh);
            for (int j = 0; j < hh; j++)
                h.AsSpan((j0 + j) * T + i0, w).CopyTo(tight.Slice(j * w, w));
            HeightArray.UpdateLayer(t.Slot, i0, j0, w, hh, tight, regenerateMipmaps: false);
            int ni0 = Math.Max(0, i0 - 1), ni1 = Math.Min(T - 1, i1 + 1), nj0 = Math.Max(0, j0 - 1), nj1 = Math.Min(T - 1, j1 + 1);
            var full = _scratchN;
            Normals(h, full, Spacing(t.Level), ni0, nj0, ni1, nj1);
            int nw = ni1 - ni0 + 1, nh = nj1 - nj0 + 1;
            var tn = _scratchTight.AsSpan(0, nw * nh * 2);
            for (int j = 0; j < nh; j++)
                full.AsSpan(((nj0 + j) * T + ni0) * 2, nw * 2).CopyTo(tn.Slice(j * nw * 2, nw * 2));
            NormalArray.UpdateLayerHalf(t.Slot, ni0, nj0, nw, nh, tn);
        }
    }
    private readonly Half[] _scratchTight = new Half[T * T * 2];

    // ── 1 m paint pages ─────────────────────────────────────────────────────────────────────────────────────────────
    private int _pageX0, _pageZ0, _pageW, _pageH, _pageCap;
    private float[] _pageTable = Array.Empty<float>();
    private readonly Dictionary<long, int> _pageOf = new();
    private readonly Stack<int> _freePages = new();
    private readonly byte[] _pageBuf = new byte[33 * 33 * 4];
    private readonly float[] _pageTexel = new float[1];
    private bool _pageBulk;

    private void BuildPaint(bool initial)
    {
        var b = Data.Bounds;
        if (initial)
        {
            _pageX0 = (int)Math.Floor(b.MinX / 32);
            _pageZ0 = (int)Math.Floor(b.MinZ / 32);
            _pageW = Math.Max(1, (int)Math.Floor((b.MaxX - 1e-6) / 32) - _pageX0 + 1);
            _pageH = Math.Max(1, (int)Math.Floor((b.MaxZ - 1e-6) / 32) - _pageZ0 + 1);
            _pageTable = new float[_pageW * _pageH];
            PageTable = Texture.CreateData("terrain.pages", _pageW, _pageH, _pageTable, TextureFormat.R, halfFloat: false, options: TextureOptions.DataTexture, register: false);
            AllocPages(Math.Max(64, NextPow2(Data.Edits.ChunkCount + 16)));
            Material.Set("uTrPageInfo", new Vector4(_pageX0 * 32f, _pageZ0 * 32f, _pageW, _pageH));
        }
        Array.Clear(_pageTable);
        _pageOf.Clear();
        _freePages.Clear();
        for (int i = _pageCap - 1; i >= 0; i--)
            _freePages.Push(i);
        _pageBulk = true;
        foreach (var (cx, cz) in Data.Edits.Chunks.ToList())
            WritePage(cx, cz);
        _pageBulk = false;
        PageTable.Update(_pageTable);
        Stats.PaintPages = _pageOf.Count;
    }
    private static int NextPow2(int v)
    {
        int p = 1;
        while (p < v)
            p <<= 1;
        return p;
    }
    private void AllocPages(int cap)
    {
        _pageCap = Math.Min(cap, 2048);
        var old = PaintArray;
        PaintArray = Texture.CreateArray("terrain.paint", 33, 33, _pageCap, TextureFormat.RGBA, TexelType.UnsignedByte,
            new TextureOptions { Srgb = false, Smooth = true, Mipmaps = false, Anisotropy = 1, Wrap = TextureWrap.Clamp }, register: false);
        Material.Set("uTrPaint", PaintArray);
        old?.Dispose();
    }
    private void RefreshPaint(TerrainRect r)
    {
        bool grew = false;
        int c0 = (r.X0 - 1) >> 5, c1 = r.X1 >> 5, d0 = (r.Z0 - 1) >> 5, d1 = r.Z1 >> 5;
        for (int cz = d0; cz <= d1; cz++)
        for (int cx = c0; cx <= c1; cx++)
        {
            if (!Data.Edits.TryGetChunk(cx, cz, out _, out _, out _))
                continue;
            if (!_pageOf.ContainsKey(TerrainEdits.Key(cx, cz)) && _freePages.Count == 0)
            {
                grew = true;
                break;
            }
            WritePage(cx, cz);
        }
        if (grew)
        {
            AllocPages(_pageCap * 2);
            BuildPaint(initial: false);
            return;
        }
        Stats.PaintPages = _pageOf.Count;
    }
    private void WritePage(int cx, int cz)
    {
        int px = cx - _pageX0, pz = cz - _pageZ0;
        if (px < 0 || pz < 0 || px >= _pageW || pz >= _pageH)
            return;
        long k = TerrainEdits.Key(cx, cz);
        if (!_pageOf.TryGetValue(k, out int layer))
        {
            if (_freePages.Count == 0)
                return;
            layer = _freePages.Pop();
            _pageOf[k] = layer;
            _pageTable[pz * _pageW + px] = layer + 1;
            _pageTexel[0] = layer + 1;
            if (!_pageBulk)
                PageTable.Update(px, pz, 1, 1, _pageTexel, regenerateMipmaps: false);   // one texel, not the table
        }
        Span<byte> px4 = stackalloc byte[4];
        for (int j = 0; j < 33; j++)
        for (int i = 0; i < 33; i++)
        {
            Data.Edits.PaintBytes(cx * 32 + i, cz * 32 + j, px4);
            int o = (j * 33 + i) * 4;
            _pageBuf[o] = px4[0];
            _pageBuf[o + 1] = px4[1];
            _pageBuf[o + 2] = px4[2];
            _pageBuf[o + 3] = px4[3];
        }
        PaintArray.UpdateLayerBytes(layer, 0, 0, 33, 33, _pageBuf, regenerateMipmaps: false);
    }

    // ── queries the renderer can answer (what is drawn) ─────────────────────────────────────────────────────────────
    /// <summary>The height the GPU draws at (x, z) right now (finest resident tile, its own triangulation; LOD-dependent —
    /// gameplay wants <see cref="TerrainData.HeightAt"/>). For tests and debug overlays.</summary>
    public float DrawnHeightAt(double x, double z)
    {
        for (int l = 0; l < Levels; l++)
        {
            int S = NodeSize(l);
            var t = Find(l, (int)Math.Floor(x / S), (int)Math.Floor(z / S));
            if (t is not { Resident: true } || t.Heights == null)
                continue;
            float sp = Spacing(l);
            double gx = (x - (t.Ix * S - sp)) / sp, gz = (z - (t.Iz * S - sp)) / sp;
            int i = Math.Clamp((int)Math.Floor(gx), 0, T - 2), j = Math.Clamp((int)Math.Floor(gz), 0, T - 2);
            float fx = (float)(gx - i), fz = (float)(gz - j);
            var h = t.Heights;
            float a = h[j * T + i], b = h[j * T + i + 1], c = h[(j + 1) * T + i], d = h[(j + 1) * T + i + 1];
            return TerrainCell.Height(GridSplit, a, b, c, d, fx, fz);   // [wyrdmark-terrain] the triangles the grid mesh really has
        }
        return Data.HeightAt(x, z);
    }

    /// <summary>[wyrdmark-terrain] The cell split the drawn grid mesh really has — read back from its index buffer (the edge the
    /// first cell's two triangles share), not from the setting: <see cref="DrawnHeightAt"/> mirrors exactly what is drawn.</summary>
    public CellSplit GridSplit
    {
        get; private set;
    }
    private static CellSplit SplitOf(Mesh m)
    {
        var ix = m.Indices16[..6].ToArray();
        // first cell: corners a = 0, b = 1, c = Q + 1, d = Q + 2; the diagonal is the one edge both triangles contain
        int a = 0, d = Q + 2;
        bool HasEdge(int t, int p, int q)
        {
            bool hp = false, hq = false;
            for (int k = 0; k < 3; k++)
            {
                hp |= ix[t * 3 + k] == p;
                hq |= ix[t * 3 + k] == q;
            }
            return hp && hq;
        }
        return HasEdge(0, a, d) && HasEdge(1, a, d) ? CellSplit.Diagonal : CellSplit.AntiDiagonal;
    }

    /// <summary>Debug: the camera instances as text (node origin, spacing, level, slot, parent slot, quadrant offset).</summary>
    public string DumpInstances(int max = 16)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < Math.Min(max, _nMain); i++)
            sb.Append($"#{i}: node=({_mainNode[i * 4]},{_mainNode[i * 4 + 1]}) s={_mainNode[i * 4 + 2]} L={_mainNode[i * 4 + 3]} slot={_mainTile[i * 4]} p={_mainTile[i * 4 + 1]} off=({_mainTile[i * 4 + 2]},{_mainTile[i * 4 + 3]})\n");
        return sb.ToString();
    }

    /// <summary>Debug / gates: coverage of the camera instances over a square window (cells of <paramref name="cell"/> m centred on
    /// the eye): counts of cells covered 0, 1 and more than once (the selection must cover every cell exactly once), and an
    /// ASCII map ('.' none, digit = level, '#' overlap).</summary>
    public (int Holes, int Once, int Overlaps, string Map) Coverage(float half = 512, float cell = 16, bool shadow = false)
    {
        int n = (int)(2 * half / cell);
        var cnt = new int[n * n];
        var lev = new int[n * n];
        float x0 = MathF.Floor((_eye.X - half) / cell) * cell, z0 = MathF.Floor((_eye.Z - half) / cell) * cell;
        var nodeA = shadow ? _shNode : _mainNode;
        var tileA = shadow ? _shTile : _mainTile;
        int count = shadow ? _nShadow : _nMain;
        for (int i = 0; i < count; i++)
        {
            float nx = nodeA[i * 4] + tileA[i * 4 + 2] * nodeA[i * 4 + 2], nz = nodeA[i * 4 + 1] + tileA[i * 4 + 3] * nodeA[i * 4 + 2], sz = Q * nodeA[i * 4 + 2];
            int i0 = (int)MathF.Round((nx - x0) / cell), i1 = (int)MathF.Round((nx + sz - x0) / cell), j0 = (int)MathF.Round((nz - z0) / cell), j1 = (int)MathF.Round((nz + sz - z0) / cell);
            for (int j = Math.Max(0, j0); j < Math.Min(n, j1); j++)
            for (int k = Math.Max(0, i0); k < Math.Min(n, i1); k++)
            {
                cnt[j * n + k]++;
                lev[j * n + k] = (int)nodeA[i * 4 + 3];
            }
        }
        int holes = 0, once = 0, over = 0;
        var sb = new System.Text.StringBuilder();
        for (int j = 0; j < n; j++)
        {
            for (int k = 0; k < n; k++)
            {
                int c = cnt[j * n + k];
                if (c == 0)
                    holes++;
                else if (c == 1)
                    once++;
                else
                    over++;
                sb.Append(c == 0 ? '.' : c > 1 ? '#' : (char)('0' + lev[j * n + k]));
            }
            sb.Append('\n');
        }
        return (holes, once, over, sb.ToString());
    }

    /// <summary>Gates: regenerate every resident tile's heights from the provider + edits on the calling thread and compare
    /// with the resident copy (which edits patched in place). Returns the largest difference (0 = identical) and the
    /// number of tiles checked.</summary>
    public (float MaxDiff, int Tiles) VerifyTiles()
    {
        var h = new float[T * T];
        float max = 0;
        int n = 0;
        foreach (var t in _tiles.Values)
        {
            if (!t.Resident || t.Heights == null)
                continue;
            int S = NodeSize(t.Level);
            float sp = Spacing(t.Level);
            Data.SampleHeights(new TerrainGrid((double)t.Ix * S - sp, (double)t.Iz * S - sp, sp, T, T), h);
            for (int i = 0; i < h.Length; i++)
                max = MathF.Max(max, MathF.Abs(h[i] - t.Heights[i]));
            n++;
        }
        return (max, n);
    }

    /// <summary>Tiles resident at each level (debug).</summary>
    /// <summary>[wyrdmark-editor] Every tile the terrain holds now (resident or in flight) — tools (the editor's terrain overlay and
    /// map). Main thread. <c>state</c>: 0 idle, 1 queued, 2 generating, 3 generated (waiting for its upload).</summary>
    public void VisitTiles(TerrainTileVisitor visit)
    {
        foreach (var t in _tiles.Values)
            visit(t.Level, t.Ix, t.Iz, t.Resident, t.State, t.Min, t.Max);
    }
    public int ResidentAt(int level)
    {
        int n = 0;
        foreach (var t in _tiles.Values)
        if (t.Level == level && t.Resident)
            n++;
        return n;
    }

    private sealed class TcData : IComponentData
    {
        public string Name { get; set; } = "terrain";
        public void SetFromJson(System.Text.Json.JsonElement json)
        {
        }
    }
}

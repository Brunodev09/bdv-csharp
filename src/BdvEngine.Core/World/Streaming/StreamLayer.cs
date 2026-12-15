// [wyrdmark-streaming] World streaming: layers (one chunk size each) and the pooled per-chunk slots the streamer moves through
// its phases. Doc: docs/native/streaming.md.
using System.Diagnostics;
using System.Numerics;

namespace BdvEngine.Streaming;

public delegate void StreamPrepareFn<T>(StreamChunk chunk, T data, StreamCancel cancel);
public delegate bool StreamBuildFn<T>(StreamChunk chunk, T data, StreamBuild build);
public delegate void StreamChunkFn<T>(StreamChunk chunk, T data);
public delegate void StreamUpdateFn<T>(StreamChunk chunk, T data, float distance, float dt);

/// <summary>[wyrdmark-streaming] What every layer has, whatever its payload type: geometry of its chunks, radii, priorities and
/// statistics. Use <see cref="StreamLayer{T}"/> (or <see cref="NodeStreamLayer"/>); fields may be changed between frames.</summary>
public abstract class StreamLayer
{
    /// <summary>Unique within its streamer (stats, <see cref="WorldStreamer.Invalidate"/>, the editor).</summary>
    public string Id = "";
    /// <summary>Chunk edge (m). Fixed once the layer is added.</summary>
    public float ChunkSize = 64;
    /// <summary>Load radius (m): a chunk loads when its nearest point is within it (from the focus or its prefetch point).</summary>
    public float Radius = 256;
    /// <summary>Unload beyond <c>Radius × (1 + Hysteresis) + ChunkSize / 2</c> (from both the focus and the prefetch point).</summary>
    public float Hysteresis = 0.15f;
    /// <summary>Seconds of focus velocity to load ahead (the prefetch point; capped at half the radius). 0 = off.</summary>
    public float Prefetch = 1.5f;
    /// <summary>Chunks behind the view direction count up to (1 + ViewWeight) × further (not within one chunk of the focus).</summary>
    public float ViewWeight = 1f;
    /// <summary>Metres added to this layer's priority distance (positive = later).</summary>
    public float PriorityBias;
    /// <summary>Tie-break between layers at the same distance: lower first (MALLEUS <c>Priority</c>).</summary>
    public int Order;
    /// <summary>LOD distance thresholds (m, ascending): LOD k while the chunk is nearer than Lods[k], else Lods.Length. Null = one
    /// LOD. A resident chunk whose LOD changes is re-prepared at the new LOD and swapped in when ready (no hole).</summary>
    public float[]? Lods;
    /// <summary>A LOD change needs the distance to cross a threshold by this fraction of it.</summary>
    public float LodHysteresis = 0.1f;
    /// <summary>Optional: false for chunks that never stream (outside the world disc).</summary>
    public Func<int, int, bool>? Exists;
    /// <summary>Job queue of this layer's prepares (Low = streaming QoS, below every frame-critical thread).</summary>
    public JobPriority JobPriority = JobPriority.Low;
    /// <summary>Prepares of this layer queued or running at once (0 = the streamer's <see cref="WorldStreamer.MaxInFlight"/>).</summary>
    public int MaxInFlight;
    /// <summary>A disabled layer keeps its chunks but starts nothing new.</summary>
    public bool Enabled = true;
    public readonly StreamLayerStats Stats = new();

    /// <summary>Chunk slots alive now (every phase, replacements included): bounded by the radius when nothing leaks.</summary>
    public int LiveChunks => All.Count;
    /// <summary>The most slots alive at once (each holds one payload: payloads made ≤ this + invalidation spares).</summary>
    public int PeakLiveChunks
    {
        get; internal set;
    }
    internal WorldStreamer? Owner;
    internal readonly Dictionary<long, ChunkSlot> Slots = new();   // the current slot per chunk key (replacements are not here)
    internal readonly List<ChunkSlot> All = new();                 // every slot of this layer not yet recycled (incl. replacements)
    internal int InFlight;
    internal Vector3[] ScanPos = Array.Empty<Vector3>();
    internal long ScanTicks;
    internal bool ScanDirty = true;
    internal int Stamp;
    /// <summary>Scans of this layer (it rescans when a focus moved ChunkSize / 8, at least RescanDistance, or RescanSeconds passed).</summary>
    public long Scans
    {
        get; internal set;
    }
    internal double BuildEst = -1, BuildDev, ReleaseEst = -1, ReleaseDev;
    /// <summary>The cost a next build is predicted at (ms): mean + 2 × mean deviation of the recent builds (the RTT-estimator
    /// rule) — a layer whose builds vary is planned for its slow ones, so it does not overshoot the frame budget.</summary>
    internal double BuildPredict => BuildEst < 0 ? 0 : BuildEst + 2 * BuildDev;
    internal double ReleasePredict => ReleaseEst < 0 ? 0 : ReleaseEst + 2 * ReleaseDev;

    internal abstract ChunkSlot RentSlot();
    internal abstract void ReturnSlot(ChunkSlot s);
    internal virtual bool HasUpdate => false;
    internal virtual void RunUpdate(ChunkSlot s, float dist, float dt)
    {
    }

    /// <summary>The LOD a chunk at <paramref name="dist"/> wants, keeping <paramref name="current"/> inside the hysteresis band.</summary>
    public int LodFor(float dist, int current = -1)
    {
        var l = Lods;
        if (l == null || l.Length == 0)
            return 0;
        int want = l.Length;
        for (int k = 0; k < l.Length; k++)
        if (dist < l[k])
        {
            want = k;
            break;
        }
        if (current < 0 || want == current)
            return want;
        // moving to a coarser LOD (further): the distance must pass the threshold by the hysteresis; finer: drop below it by it
        if (want > current)
        {
            float t = l[current];
            return dist >= t * (1 + LodHysteresis) ? want : current;
        }
        else
        {
            float t = l[want];
            return dist < t * (1 - LodHysteresis) ? want : current;
        }
    }
}

/// <summary>
/// [wyrdmark-streaming] A streamed layer with a pooled payload <typeparamref name="T"/> per chunk.
/// <code>
/// streamer.Add(new StreamLayer&lt;Tile&gt; { Id = "terrain", ChunkSize = 64, Radius = 1200,
///     Prepare = (c, tile, ct) => tile.Generate(c, ct),         // worker thread: pure CPU into the payload
///     Build   = (c, tile, b) => { b.Await(GpuUploads.Mesh(tile.Mesh)); return true; },   // main thread, budgeted
///     Ready   = (c, tile) => tile.Node.Visible = true,          // main: every fence done
///     Release = (c, tile) => tile.Node.Free() });               // main: left / replaced
/// </code>
/// Payloads are reused (Create once per pool miss, Reset before reuse): a streaming world makes no garbage once warm. Every
/// Build is matched by one Release (also for a chunk dropped in the middle of a sliced build).
/// </summary>
public class StreamLayer<T> : StreamLayer where T : class
{
    /// <summary>Makes a payload when the pool is empty (default: <c>Activator.CreateInstance&lt;T&gt;()</c>).</summary>
    public Func<T>? Create;
    /// <summary>Worker thread (optional): fill the payload for the chunk. Must only read data nobody writes meanwhile.</summary>
    public StreamPrepareFn<T>? Prepare;
    /// <summary>Main thread, within the budget: make the engine objects. Return false to be called again next frame (sliced).
    /// Null = nothing to build (a pure data layer: colliders, nav, AI zones).</summary>
    public StreamBuildFn<T>? Build;
    /// <summary>Main thread: the chunk's build and fences are done (show it).</summary>
    public StreamChunkFn<T>? Ready;
    /// <summary>Main thread: the chunk left, was replaced (after the replacement's Ready) or the streamer was cleared.</summary>
    public StreamChunkFn<T>? Release;
    /// <summary>Before a payload returns to the pool (after Release, or a discarded prepare).</summary>
    public Action<T>? Reset;
    /// <summary>Main thread, every frame, for Ready chunks (distance from the nearest focus) — keep it cheap.</summary>
    public StreamUpdateFn<T>? Update;

    private readonly Stack<T> _pool = new();
    private readonly Stack<ChunkSlot<T>> _slotPool = new();
    /// <summary>Payloads made since the layer was added (a stable number once warm = no leak).</summary>
    public int PayloadsCreated
    {
        get; private set;
    }
    public int PooledPayloads => _pool.Count;

    /// <summary>The Ready payload of chunk (cx, cz), if resident (main thread).</summary>
    public bool TryGet(int cx, int cz, out T data)
    {
        if (Slots.TryGetValue(StreamChunk.Pack(cx, cz), out var s) && s.Phase == ChunkPhase.Ready && s.EverBuilt)
        {
            data = ((ChunkSlot<T>)s).Data!;
            return true;
        }
        data = null!;
        return false;
    }
    /// <summary>The Ready payload of the chunk containing world point (x, z).</summary>
    public bool TryGetAt(float x, float z, out T data) => TryGet((int)MathF.Floor(x / ChunkSize), (int)MathF.Floor(z / ChunkSize), out data);

    /// <summary>Every Ready chunk and its payload (main thread; do not add/remove chunks while iterating).</summary>
    public void ForEachReady(StreamChunkFn<T> fn)
    {
        foreach (var s in All)
        if (s.Phase == ChunkPhase.Ready && s.EverBuilt)
            fn(s.Chunk, ((ChunkSlot<T>)s).Data!);
    }

    internal T RentPayload()
    {
        if (_pool.TryPop(out var d))
            return d;
        PayloadsCreated++;
        return Create != null ? Create() : Activator.CreateInstance<T>();
    }
    internal void ReturnPayload(T d)
    {
        try
        {
            Reset?.Invoke(d);
        }
        catch (Exception e) { WorldStreamer.Fault(this, "reset", e); }
        _pool.Push(d);
    }

    internal override ChunkSlot RentSlot()
    {
        var s = _slotPool.TryPop(out var x) ? x : new ChunkSlot<T>(this);
        s.Data = RentPayload();
        return s;
    }
    internal override void ReturnSlot(ChunkSlot s)
    {
        var t = (ChunkSlot<T>)s;
        if (t.Data != null)
        {
            ReturnPayload(t.Data);
            t.Data = null;
        }
        t.ResetSlot();
        _slotPool.Push(t);
    }
    internal override bool HasUpdate => Update != null;
    internal virtual bool HasPrepareFn => Prepare != null;
    internal override void RunUpdate(ChunkSlot s, float dist, float dt) => Update!(s.Chunk, ((ChunkSlot<T>)s).Data!, dist, dt);

    internal void DoPrepare(ChunkSlot<T> s, StreamCancel ct) => Prepare!(s.Chunk, s.Data!, ct);
    internal bool DoBuild(ChunkSlot<T> s, StreamBuild b) => Build == null || Build(s.Chunk, s.Data!, b);
    internal void DoReady(ChunkSlot<T> s) => Ready?.Invoke(s.Chunk, s.Data!);
    internal void DoRelease(ChunkSlot<T> s) => Release?.Invoke(s.Chunk, s.Data!);
}

internal enum ChunkPhase : byte
{
    Free, Queued, Preparing, Prepared, Building, Uploading, Ready, Releasing
}

/// <summary>A chunk's life in the streamer (pooled per layer). Main-thread fields except where noted.</summary>
internal abstract class ChunkSlot
{
    public readonly StreamLayer Layer;
    public StreamChunk Chunk;
    public ChunkPhase Phase;
    public float Score;
    public JobHandle Job;
    public int CancelGen;           // bumped to cancel the running prepare (read by workers)
    public int ScanStamp;
    public int BuildSlices;
    public bool Dropped, Requeue, Faulted, EverBuilt, Rebuild;
    public ChunkSlot? Replaces, ReplacedBy;
    public GpuFence[] Fences = Array.Empty<GpuFence>();
    public int FenceCount;
    public double PrepareMs;        // written by the worker
    public int WantLod;
    public int AllIndex = -1;       // position in Layer.All
    protected ChunkSlot(StreamLayer layer)
    {
        Layer = layer;
    }
    /// <summary>Swap the payload for a fresh one from the pool (the old one, possibly half-written by a cancelled prepare, goes back).</summary>
    public abstract void FreshPayload();
    public void AddFence(GpuFence f)
    {
        if (FenceCount == Fences.Length)
            Array.Resize(ref Fences, Math.Max(4, Fences.Length * 2));
        Fences[FenceCount++] = f;
    }
    public bool FencesDone()
    {
        for (int i = 0; i < FenceCount; i++)
        if (!Fences[i].IsDone)
            return false;
        return true;
    }
    public void ResetSlot()
    {
        Phase = ChunkPhase.Free;
        Job = default;
        ScanStamp = 0;
        BuildSlices = 0;
        Dropped = Requeue = Faulted = EverBuilt = Rebuild = false;
        Replaces = ReplacedBy = null;
        for (int i = 0; i < FenceCount; i++)
            Fences[i] = default;
        FenceCount = 0;
        PrepareMs = 0;
        Score = 0;
        WantLod = 0;
        AllIndex = -1;
        Interlocked.Increment(ref CancelGen);
    }
    public abstract bool HasPrepare
    {
        get;
    }
    public abstract void RunPrepare();     // worker
    public abstract bool RunBuild(StreamBuild b);
    public abstract void RunReady();
    public abstract void RunRelease();
}

internal sealed class ChunkSlot<T> : ChunkSlot where T : class
{
    public T? Data;
    private readonly StreamLayer<T> _l;
    public ChunkSlot(StreamLayer<T> l) : base(l) { _l = l; }
    public override bool HasPrepare => _l.HasPrepareFn;
    public override void FreshPayload()
    {
        if (Data != null)
            _l.ReturnPayload(Data);
        Data = _l.RentPayload();
    }
    public override void RunPrepare()
    {
        int gen = Volatile.Read(ref CancelGen);
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            var ct = new StreamCancel(this, gen);
            if (!ct.IsCancelled)
                _l.DoPrepare(this, ct);
        }
        catch (Exception e) { Faulted = true; WorldStreamer.Fault(_l, $"prepare {Chunk}", e); }
        PrepareMs = (Stopwatch.GetTimestamp() - t0) * WorldStreamer.MsPerTick;
    }
    public override bool RunBuild(StreamBuild b) => _l.DoBuild(this, b);
    public override void RunReady() => _l.DoReady(this);
    public override void RunRelease() => _l.DoRelease(this);
}

/// <summary>
/// [wyrdmark-streaming] A layer whose chunks are scene nodes — MALLEUS's <c>StreamLayer</c> contract on the engine streamer:
/// a worker-thread plan (any object), a main-thread node built from it at WORLD coordinates and parented under
/// <see cref="WorldStreamer.Root"/> hidden, shown once its fences are done, removed (and <see cref="DisposeNode"/>d) when it
/// leaves. <see cref="UpdateNode"/> runs every frame with the distance (LOD switching).
/// </summary>
public sealed class NodeStreamLayer : StreamLayer<NodeStreamLayer.Cell>
{
    public sealed class Cell
    {
        public object? Plan; public SimObject? Node;
    }
    public delegate object? PlanFn(StreamChunk chunk, StreamCancel cancel);
    public delegate SimObject? NodeFn(StreamChunk chunk, object? plan, StreamBuild build);

    /// <summary>Worker thread (optional): plan the chunk (read the world; no engine objects).</summary>
    public PlanFn? PrepareObj;
    /// <summary>Main thread: the node for the chunk (null = empty chunk).</summary>
    public NodeFn BuildNode = static (_, _, _) => null;
    public Action<SimObject>? DisposeNode;
    public Action<SimObject, float, float>? UpdateNode;

    public NodeStreamLayer(string id, float chunk = 64, float radius = 200)
    {
        Id = id;
        ChunkSize = chunk;
        Radius = radius;
        Prepare = (c, cell, ct) => { if (PrepareObj != null) cell.Plan = PrepareObj(c, ct); };
        Build = (c, cell, b) =>
        {
            cell.Node = BuildNode(c, cell.Plan, b);
            cell.Plan = null;
            if (cell.Node != null)
            {
                cell.Node.Visible = false;
                Owner?.Root.AddChild(cell.Node);
            }
            return true;
        };
        Ready = static (c, cell) => { if (cell.Node != null) cell.Node.Visible = true; };
        Release = (c, cell) =>
        {
            var n = cell.Node;
            if (n == null)
                return;
            cell.Node = null;
            n.Parent?.RemoveChild(n);
            DisposeNode?.Invoke(n);
        };
        Update = (c, cell, dist, dt) => { if (cell.Node != null) UpdateNode?.Invoke(cell.Node, dist, dt); };
        Reset = static cell => { cell.Plan = null; cell.Node = null; };
    }
    internal override bool HasPrepareFn => PrepareObj != null;
}

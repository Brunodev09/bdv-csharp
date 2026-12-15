// [wyrdmark-streaming] The engine's chunked-world streaming service (promoted and redesigned from MALLEUS's
// Malleus/World/Streamer.cs). Doc: docs/native/streaming.md. Gate: tools/check_streaming.cs.
using System.Diagnostics;
using System.Numerics;

namespace BdvEngine.Streaming;

/// <summary>
/// [wyrdmark-streaming] A chunked-world streaming service: layers of square chunks (one chunk size each) load around one or
/// more foci. Each chunk is <c>Prepare</c>d on the job system's graph workers (pure CPU: generation, meshing, collider data,
/// scatter), then <c>Build</c>-ed on the main thread inside a per-frame millisecond budget, shown when its GPU fences are done,
/// and <c>Release</c>d when it leaves. Priority by distance, view direction and velocity (prefetch ahead), hysteresis,
/// cancellation of stale work, in-flight limits, LOD swaps and invalidations without holes, per-layer stats.
/// <code>
/// var streamer = new WorldStreamer("world") { BudgetMs = 2 };
/// streamer.Add(new StreamLayer&lt;Tile&gt; { Id = "terrain", ChunkSize = 64, Radius = 1200, Prepare = …, Build = …, Release = … });
/// // every frame (main thread):
/// streamer.SetFocus(cam.Position, cam.Forward, velocity);
/// streamer.Update(dt);                       // or streamer.AttachToEngine() once: runs at EngineFrame.End
/// </code>
/// Not thread-safe: one thread (the main thread) calls everything except what runs inside Prepare.
/// </summary>
public sealed class WorldStreamer
{
    internal static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
    private static readonly List<WorldStreamer> s_all = new();
    /// <summary>Every streamer made in this run (the editor's streaming panel lists them).</summary>
    public static IReadOnlyList<WorldStreamer> All => s_all;

    public readonly string Name;
    /// <summary>Main-thread milliseconds per frame for Build + Release (all layers). One build always runs per frame when one
    /// is ready, so streaming never stalls; the loader raises it until <see cref="Ready"/>.</summary>
    public double BudgetMs = 2.0;
    /// <summary>Prepares queued or running at once, all layers (default: graph workers × 2, at least 4).</summary>
    public int MaxInFlight = Math.Max(4, Jobs.GraphWorkers * 2);
    /// <summary>Releases always done per frame even over budget (memory never piles up behind builds).</summary>
    public int MinReleasesPerFrame = 4;
    /// <summary>The wanted set is recomputed when a focus moved this far (m) or <see cref="RescanSeconds"/> passed.</summary>
    public float RescanDistance = 4f;
    public float RescanSeconds = 0.25f;

    /// <summary>Where <see cref="NodeStreamLayer"/>s put their nodes (add it to the scene once).</summary>
    public SimObject Root => _root ??= new SimObject(-9100 - s_all.IndexOf(this), "stream:" + Name);
    private SimObject? _root;

    // ── stats (plain fields) ──
    /// <summary>Main-thread ms of the last <see cref="Update"/> (scan + dispatch + builds + releases + fences) and the max seen.</summary>
    public double FrameMs, FrameMsMax;
    /// <summary>Frames whose builds + releases exceeded <see cref="BudgetMs"/> by more than 0.25 ms (a single build longer than
    /// the budget — the guaranteed one — counts).</summary>
    public long Frames, OverBudgetFrames, Scans;
    /// <summary>Prepares queued or running now.</summary>
    public int InFlight;

    private readonly List<StreamLayer> _layers = new();
    private StreamFocus[] _foci = new StreamFocus[1];
    private int _focusCount;
    private bool _scanDirty = true;
    /// <summary>Main-thread ms of the last frame's scans (0 when no layer rescanned) and the max seen.</summary>
    public double ScanMs, ScanMsMax;
    private readonly List<ChunkSlot> _queued = new(), _preparing = new(), _prepared = new(), _building = new(), _uploading = new(), _releasing = new();
    private int _qHead;
    private bool _queueSorted;
    private static readonly Comparison<ChunkSlot> s_byScore = static (a, b) => a.Score.CompareTo(b.Score);
    private static readonly Action<object?> s_prepare = static o => ((ChunkSlot)o!).RunPrepare();
    private int _frameNo;
    private bool _attached;
    private readonly Action _engineHook;

    public WorldStreamer(string name = "world")
    {
        Name = name;
        _engineHook = () => Update(_hookDt());
        lock (s_all)
            s_all.Add(this);
    }

    public IReadOnlyList<StreamLayer> Layers => _layers;
    public StreamLayer? Layer(string id)
    {
        foreach (var l in _layers)
        if (l.Id == id)
            return l;
        return null;
    }

    /// <summary>Add a layer (before or while streaming). Ids are unique; the chunk size is fixed from now on.</summary>
    public T Add<T>(T layer) where T : StreamLayer
    {
        if (layer.Owner != null)
            throw new InvalidOperationException($"[stream] layer {layer.Id} already belongs to a streamer");
        if (Layer(layer.Id) != null)
            throw new InvalidOperationException($"[stream] duplicate layer {layer.Id}");
        if (!(layer.ChunkSize > 0))
            throw new ArgumentException($"[stream] layer {layer.Id}: ChunkSize must be > 0");
        layer.Owner = this;
        _layers.Add(layer);
        _scanDirty = true;
        return layer;
    }

    /// <summary>Remove a layer: its chunks are released at once.</summary>
    public void Remove(StreamLayer layer)
    {
        if (layer.Owner != this)
            return;
        ClearLayer(layer);
        _layers.Remove(layer);
        layer.Owner = null;
    }

    // ───────────────────────────── foci ─────────────────────────────

    /// <summary>Focus 0 (the camera / local player): position, view direction (XZ used) and velocity (prefetch).</summary>
    public void SetFocus(Vector3 position, Vector3 forward = default, Vector3 velocity = default)
    {
        if (_focusCount == 0)
            _focusCount = 1;
        _foci[0] = new StreamFocus(position, forward, velocity);
    }
    /// <summary>Another focus (a server streams around every player); returns its index for <see cref="UpdateFocus"/>.</summary>
    public int AddFocus(StreamFocus f)
    {
        for (int i = 0; i < _focusCount; i++)
        if (!_foci[i].Active)
        {
            f.Active = true;
            _foci[i] = f;
            _scanDirty = true;
            return i;
        }
        if (_focusCount == _foci.Length)
            Array.Resize(ref _foci, _foci.Length * 2);
        f.Active = true;
        _foci[_focusCount] = f;
        _scanDirty = true;
        return _focusCount++;
    }
    public void UpdateFocus(int index, Vector3 position, Vector3 forward = default, Vector3 velocity = default)
    {
        if ((uint)index >= (uint)_focusCount)
            throw new ArgumentOutOfRangeException(nameof(index));
        _foci[index] = new StreamFocus(position, forward, velocity);
    }
    public void RemoveFocus(int index)
    {
        if ((uint)index < (uint)_focusCount)
        {
            _foci[index].Active = false;
            _scanDirty = true;
        }
    }
    public int FocusCount => _focusCount;
    public StreamFocus Focus(int i) => _foci[i];

    // ───────────────────────────── engine hook ─────────────────────────────

    /// <summary>Run <see cref="Update"/> at every <see cref="EngineFrame.End"/> (after the game's tick, before rendering — and
    /// before the engine pumps <c>GpuUploads</c>). The game keeps calling <see cref="SetFocus"/> in its update.</summary>
    public void AttachToEngine(Func<float>? deltaTime = null)
    {
        if (_attached)
            return;
        _hookDt = deltaTime ?? (() => (float)Time.Delta);
        EngineFrame.End += _engineHook;
        _attached = true;
    }
    public void DetachFromEngine()
    {
        if (!_attached)
            return;
        EngineFrame.End -= _engineHook;
        _attached = false;
    }
    private Func<float> _hookDt = () => 0f;

    // ───────────────────────────── the frame ─────────────────────────────

    /// <summary>One streaming step (main thread): rescan when the focus moved, collect finished prepares, start new ones,
    /// build / release within <see cref="BudgetMs"/>, show chunks whose fences are done, per-chunk updates.</summary>
    public void Update(float dt = 0)
    {
        long t0 = Stopwatch.GetTimestamp();
        _frameNo++;
        Frames++;
        if (_focusCount > 0)
        {
            bool any = false;
            foreach (var L in _layers)
            if (NeedScan(L, t0))
            {
                ScanLayer(L, t0);
                any = true;
            }
            _scanDirty = false;
            if (any)
            {
                ScanMs = (Stopwatch.GetTimestamp() - t0) * MsPerTick;
                if (ScanMs > ScanMsMax)
                    ScanMsMax = ScanMs;
            }
            else
                ScanMs = 0;
        }
        Collect();
        Dispatch();
        long deadline = t0 + (long)(BudgetMs / MsPerTick);
        long b0 = Stopwatch.GetTimestamp();
        foreach (var l in _layers)
            l.Stats.FrameMs = 0;
        WorkWithinBudget(deadline);
        CheckFences();
        double workMs = (Stopwatch.GetTimestamp() - b0) * MsPerTick;
        if (workMs > BudgetMs + 0.25)
            OverBudgetFrames++;
        if (dt >= 0)
            RunUpdates(dt);
        FrameMs = (Stopwatch.GetTimestamp() - t0) * MsPerTick;
        if (FrameMs > FrameMsMax)
            FrameMsMax = FrameMs;
    }

    private bool NeedScan(StreamLayer L, long now)
    {
        if (_scanDirty || L.ScanDirty)
            return true;
        if ((now - L.ScanTicks) * MsPerTick >= RescanSeconds * 1000)
            return true;
        // a layer rescans when a focus moved an eighth of its chunk (at least RescanDistance): the 512 m far layer does not
        // rescan every 4 m of a gallop
        float d = MathF.Max(RescanDistance, L.ChunkSize * 0.125f), d2 = d * d;
        if (L.ScanPos.Length < _focusCount)
            return true;
        for (int i = 0; i < _focusCount; i++)
        {
            if (!_foci[i].Active)
                continue;
            var p = _foci[i].Position;
            var q = L.ScanPos[i];
            float dx = p.X - q.X, dz = p.Z - q.Z;
            if (dx * dx + dz * dz > d2)
                return true;
        }
        return false;
    }

    // ───────────────────────────── scan: the wanted set and priorities ─────────────────────────────

    /// <summary>A focus's geometry for one layer's scan (computed once per scan, not per candidate chunk).</summary>
    private struct FocusGeo
    {
        public Vector2 P, A, Fwd; public bool Active, HasFwd;
    }
    private FocusGeo[] _geo = new FocusGeo[1];

    private void ScanLayer(StreamLayer L, long now)
    {
        Scans++;
        L.Scans++;
        L.ScanTicks = now;
        L.ScanDirty = false;
        if (L.ScanPos.Length < _focusCount)
            L.ScanPos = new Vector3[_foci.Length];
        for (int i = 0; i < _focusCount; i++)
            L.ScanPos[i] = _foci[i].Position;
        int stamp = ++L.Stamp;
        if (!L.Enabled)
        {
            foreach (var s in L.All)
                s.ScanStamp = stamp;
            return;
        }   // a disabled layer keeps what it has
        if (_geo.Length < _focusCount)
            _geo = new FocusGeo[_foci.Length];
        for (int f = 0; f < _focusCount; f++)
        {
            ref var F = ref _foci[f];
            ref var G = ref _geo[f];
            G.Active = F.Active;
            if (!F.Active)
                continue;
            Prefetch(L, f, out G.P, out G.A);
            var fw = new Vector2(F.Forward.X, F.Forward.Z);
            float fl = fw.Length();
            G.HasFwd = fl > 1e-4f && L.ViewWeight > 0;
            G.Fwd = G.HasFwd ? fw / fl : default;
        }
        float S = L.ChunkSize, R = L.Radius;
        int wanted = 0;
        for (int f = 0; f < _focusCount; f++)
        {
            if (!_geo[f].Active)
                continue;
            var p = _geo[f].P;
            var a = _geo[f].A;
            float minX = MathF.Min(p.X, a.X) - R, maxX = MathF.Max(p.X, a.X) + R, minZ = MathF.Min(p.Y, a.Y) - R, maxZ = MathF.Max(p.Y, a.Y) + R;
            int i0 = (int)MathF.Floor(minX / S), i1 = (int)MathF.Floor(maxX / S), j0 = (int)MathF.Floor(minZ / S), j1 = (int)MathF.Floor(maxZ / S);
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    long key = StreamChunk.Pack(i, j);
                    bool have = L.Slots.TryGetValue(key, out var slot);
                    if (have && slot!.ScanStamp == stamp)
                        continue;   // already scored from all foci this scan
                    Score(L, i, j, out float score, out bool load, out bool keep, out float near);
                    if (!load && !(have && keep))
                        continue;
                    if (!have)
                    {
                        if (L.Exists != null && !L.Exists(i, j))
                            continue;
                        slot = L.RentSlot();
                        slot.Chunk = new StreamChunk(i, j, S, L.LodFor(near, -1), 0);
                        slot.Phase = ChunkPhase.Queued;
                        L.Stats.Queued++;
                        L.Slots[key] = slot;
                        AddAll(L, slot);
                        _queued.Add(slot);
                        _queueSorted = false;
                    }
                    slot!.ScanStamp = stamp;
                    slot.Score = score;
                    slot.WantLod = L.LodFor(near, slot.Chunk.Lod);
                    if (slot.ReplacedBy != null)
                        slot.ReplacedBy.Score = score;
                    wanted++;
                }
        }
        L.Stats.Wanted = wanted;
        // everything not touched by this scan is out of range (beyond the keep radius of every focus): drop it; LOD changes
        for (int k = L.All.Count - 1; k >= 0; k--)
        {
            if (k >= L.All.Count)
                continue;      // (drops swap-remove; a dropped replacement can shorten the list)
            var s = L.All[k];
            if (s.Replaces != null)
                continue;   // a replacement follows the chunk it replaces
            if (s.ScanStamp != stamp)
            {
                // outside the load window: kept inside the hysteresis band, else dropped
                Score(L, s.Chunk.X, s.Chunk.Z, out float score, out _, out bool keep, out float near);
                if (!keep)
                {
                    DropChunk(s);
                    continue;
                }
                s.ScanStamp = stamp;
                s.Score = score;
                s.WantLod = L.LodFor(near, s.Chunk.Lod);
                if (s.ReplacedBy != null)
                    s.ReplacedBy.Score = score;
            }
            if (s.Phase != ChunkPhase.Ready)
                continue;
            if (s.ReplacedBy is { } rep && rep.Chunk.Lod != s.WantLod && !s.Rebuild && rep.Phase is ChunkPhase.Queued or ChunkPhase.Preparing or ChunkPhase.Prepared)
            {
                // the replacement under way is for a LOD that is no longer wanted: replace the replacement
                s.ReplacedBy = null;
                rep.Replaces = null;
                DropDetached(rep);
            }
            if (s.ReplacedBy == null && (s.WantLod != s.Chunk.Lod || s.Rebuild))
                StartReplacement(s, s.WantLod);
        }
        _queueSorted = false;
    }

    /// <summary>Focus f's XZ position and its prefetch point for layer L.</summary>
    private void Prefetch(StreamLayer L, int f, out Vector2 p, out Vector2 a)
    {
        ref var F = ref _foci[f];
        p = new Vector2(F.Position.X, F.Position.Z);
        a = p;
        if (L.Prefetch > 0)
        {
            var v = new Vector2(F.Velocity.X, F.Velocity.Z);
            float sp = v.Length();
            if (sp > 0.01f)
            {
                float ahead = MathF.Min(sp * L.Prefetch, L.Radius * 0.5f);
                a = p + v / sp * ahead;
            }
        }
    }

    /// <summary>Priority (lower first) of chunk (i, j) over every focus (the geometry of the layer's current scan); whether it
    /// should load / may stay; the nearest distance (LOD).</summary>
    private void Score(StreamLayer L, int i, int j, out float score, out bool load, out bool keep, out float nearest)
    {
        float S = L.ChunkSize, R = L.Radius, Rk = R * (1 + L.Hysteresis) + S * 0.5f;
        score = float.MaxValue;
        load = keep = false;
        nearest = float.MaxValue;
        float x0 = i * S, z0 = j * S, cx = x0 + S * 0.5f, cz = z0 + S * 0.5f;
        for (int f = 0; f < _focusCount; f++)
        {
            ref var G = ref _geo[f];
            if (!G.Active)
                continue;
            float d0 = RectDist(x0, z0, S, G.P), da = RectDist(x0, z0, S, G.A);
            if (d0 < nearest)
                nearest = d0;
            if (d0 <= R || da <= R)
                load = true;
            if (d0 <= Rk || da <= Rk)
                keep = true;
            float b = MathF.Min(d0, da + S * 0.5f);
            if (G.HasFwd && d0 > S)
            {
                float dx = cx - G.P.X, dz = cz - G.P.Y, dl = MathF.Sqrt(dx * dx + dz * dz);
                if (dl > 1e-4f)
                    b *= 1 + L.ViewWeight * 0.5f * (1 - (dx * G.Fwd.X + dz * G.Fwd.Y) / dl);
            }
            if (b < score)
                score = b;
        }
        score += L.PriorityBias + L.Order * 0.01f;
    }

    private static float RectDist(float x0, float z0, float s, Vector2 p)
    {
        float dx = MathF.Max(MathF.Max(x0 - p.X, 0), p.X - (x0 + s));
        float dz = MathF.Max(MathF.Max(z0 - p.Y, 0), p.Y - (z0 + s));
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    // ───────────────────────────── phases ─────────────────────────────

    private static void Count(StreamLayer L, ChunkPhase ph, int d)
    {
        var s = L.Stats;
        switch (ph)
        {
            case ChunkPhase.Queued:
                s.Queued += d;
                break;
            case ChunkPhase.Preparing:
                s.Preparing += d;
                break;
            case ChunkPhase.Prepared:
                s.Prepared += d;
                break;
            case ChunkPhase.Building:
                s.Building += d;
                break;
            case ChunkPhase.Uploading:
                s.Uploading += d;
                break;
            case ChunkPhase.Ready:
                s.Resident += d;
                break;
            case ChunkPhase.Releasing:
                s.Releasing += d;
                break;
        }
    }
    private static void SetPhase(ChunkSlot s, ChunkPhase ph)
    {
        Count(s.Layer, s.Phase, -1);
        s.Phase = ph;
        Count(s.Layer, ph, +1);
    }

    /// <summary>The chunk is out of range (or the layer / streamer is cleared): stop whatever it is doing.</summary>
    private void DropChunk(ChunkSlot s)
    {
        var L = s.Layer;
        if (s.ReplacedBy != null)
        {
            var r = s.ReplacedBy;
            s.ReplacedBy = null;
            r.Replaces = null;
            DropDetached(r);
        }
        if (L.Slots.TryGetValue(s.Chunk.Key, out var cur) && cur == s)
            L.Slots.Remove(s.Chunk.Key);
        DropDetached(s);
    }

    /// <summary>Drop a slot that is no longer in the layer's map (an out-of-range chunk, or a replacement that lost its target).</summary>
    private void DropDetached(ChunkSlot s)
    {
        s.Dropped = true;
        switch (s.Phase)
        {
            case ChunkPhase.Queued:
                Recycle(s);
                break;                    // its queue entry is skipped (phase Free) and compacted
            case ChunkPhase.Preparing:
                Interlocked.Increment(ref s.CancelGen);
                if (Jobs.Cancel(s.Job))
                    s.Layer.Stats.Cancelled++;
                break;                                                     // recycled when its job completes (Collect)
            case ChunkPhase.Prepared:
                s.Layer.Stats.Discarded++;
                _prepared.Remove(s);
                Recycle(s);
                break;
            case ChunkPhase.Building:
            case ChunkPhase.Uploading:
            case ChunkPhase.Ready:
                if (s.Phase == ChunkPhase.Building)
                    _building.Remove(s);
                if (s.Phase == ChunkPhase.Uploading)
                    _uploading.Remove(s);
                SetPhase(s, ChunkPhase.Releasing);
                _releasing.Add(s);
                break;
        }
    }

    private void Recycle(ChunkSlot s)
    {
        var L = s.Layer;
        Count(L, s.Phase, -1);
        s.Phase = ChunkPhase.Free;
        int i = s.AllIndex;
        if (i >= 0 && i < L.All.Count && L.All[i] == s)
        {
            var last = L.All[^1];
            L.All[i] = last;
            last.AllIndex = i;
            L.All.RemoveAt(L.All.Count - 1);
        }
        L.ReturnSlot(s);
    }
    private static void AddAll(StreamLayer L, ChunkSlot s)
    {
        s.AllIndex = L.All.Count;
        L.All.Add(s);
        if (L.All.Count > L.PeakLiveChunks)
            L.PeakLiveChunks = L.All.Count;
    }

    /// <summary>Prepare a new version of a shown chunk (another LOD, or after an invalidation) while it stays shown.</summary>
    private void StartReplacement(ChunkSlot old, int lod)
    {
        var L = old.Layer;
        var r = L.RentSlot();
        r.Chunk = new StreamChunk(old.Chunk.X, old.Chunk.Z, old.Chunk.Size, lod, old.Chunk.Version + (old.Rebuild ? 1 : 0));
        old.Rebuild = false;
        r.Score = old.Score;
        r.WantLod = lod;
        r.ScanStamp = old.ScanStamp;
        r.Replaces = old;
        old.ReplacedBy = r;
        r.Phase = ChunkPhase.Queued;
        L.Stats.Queued++;
        AddAll(L, r);
        _queued.Add(r);
        _queueSorted = false;
    }

    /// <summary>Finished prepares → Prepared (or recycled when stale).</summary>
    private void Collect()
    {
        for (int k = _preparing.Count - 1; k >= 0; k--)
        {
            var s = _preparing[k];
            if (!s.Job.IsCompleted)
                continue;
            _preparing[k] = _preparing[^1];
            _preparing.RemoveAt(_preparing.Count - 1);
            InFlight--;
            s.Layer.InFlight--;
            var L = s.Layer;
            L.Stats.Prepares++;
            if (s.PrepareMs > 0)
            {
                L.Stats.PrepareMsAvg = L.Stats.PrepareMsAvg == 0 ? s.PrepareMs : L.Stats.PrepareMsAvg * 0.9 + s.PrepareMs * 0.1;
                if (s.PrepareMs > L.Stats.PrepareMsMax)
                    L.Stats.PrepareMsMax = s.PrepareMs;
            }
            s.Job = default;
            if (s.Dropped)
            {
                Recycle(s);
                continue;
            }
            if (s.Requeue)
            {
                // invalidated while preparing: prepare again with fresh data (the payload is reset first)
                s.Requeue = false;
                ReprepPayload(s);
                SetPhase(s, ChunkPhase.Queued);
                _queued.Add(s);
                _queueSorted = false;
                continue;
            }
            if (s.Faulted)
            {
                // resident but empty (no Build / Ready / Release): not retried every scan; Invalidate retries it
                L.Stats.Faults++;
                s.Faulted = false;
                SetPhase(s, ChunkPhase.Ready);
                if (s.Replaces is { } old)
                {
                    s.Replaces = null;
                    old.ReplacedBy = null;
                }   // keep showing the old version
                continue;
            }
            SetPhase(s, ChunkPhase.Prepared);
            _prepared.Add(s);
        }
    }

    private static void ReprepPayload(ChunkSlot s) => s.FreshPayload();   // the old one may hold half-written results

    /// <summary>Queued → Preparing, most important first, while the in-flight limits allow.</summary>
    private void Dispatch()
    {
        if (!_queueSorted)
        {
            // compact (drop slots that left the Queued phase) then sort by score
            int w = 0;
            for (int r = _qHead; r < _queued.Count; r++)
            {
                var s = _queued[r];
                if (s.Phase == ChunkPhase.Queued)
                    _queued[w++] = s;
            }
            _queued.RemoveRange(w, _queued.Count - w);
            _qHead = 0;
            _queued.Sort(s_byScore);
            _queueSorted = true;
        }
        while (_qHead < _queued.Count)
        {
            var s = _queued[_qHead];
            if (s.Phase != ChunkPhase.Queued)
            {
                _qHead++;
                continue;
            }
            var L = s.Layer;
            if (!L.Enabled)
            {
                _qHead++;
                _deferred.Add(s);
                continue;
            }
            if (!s.HasPrepare)
            {
                _qHead++;
                SetPhase(s, ChunkPhase.Prepared);
                _prepared.Add(s);
                continue;
            }
            int cap = L.MaxInFlight > 0 ? L.MaxInFlight : MaxInFlight;
            if (InFlight >= MaxInFlight)
                break;
            if (L.InFlight >= cap)
            {
                _qHead++;
                _deferred.Add(s);
                continue;
            }   // this layer is full: let others go first
            _qHead++;
            // prepare at the LOD wanted now (the chunk may have waited in the queue while the focus moved)
            if (s.WantLod != s.Chunk.Lod && s.Replaces == null)
                s.Chunk = new StreamChunk(s.Chunk.X, s.Chunk.Z, s.Chunk.Size, s.WantLod, s.Chunk.Version);
            SetPhase(s, ChunkPhase.Preparing);
            s.Job = Jobs.Run(s_prepare, s, priority: L.JobPriority);
            InFlight++;
            L.InFlight++;
            _preparing.Add(s);
        }
        if (_deferred.Count > 0)
        {
            // put the deferred ones back at the head, in order (they keep their place for the next frame)
            _qHead -= _deferred.Count;
            for (int k = 0; k < _deferred.Count; k++)
                _queued[_qHead + k] = _deferred[k];
            _deferred.Clear();
        }
        if (_qHead > 0 && _qHead >= _queued.Count)
        {
            _queued.Clear();
            _qHead = 0;
        }
    }
    private readonly List<ChunkSlot> _deferred = new();

    /// <summary>Sliced builds first, then releases (at least <see cref="MinReleasesPerFrame"/>), then new builds by priority —
    /// until the deadline; one build per frame always runs.</summary>
    private void WorkWithinBudget(long deadline)
    {
        bool built = false;
        // 1. sliced builds in progress
        for (int k = 0; k < _building.Count;)
        {
            if (built && Stopwatch.GetTimestamp() >= deadline)
                break;
            var s = _building[k];
            if (RunBuild(s, deadline))
                _building.RemoveAt(k);
            else
                k++;
            built = true;
        }
        // 2. releases
        int rel = 0;
        while (_releasing.Count > 0)
        {
            var s = _releasing[^1];
            var L = s.Layer;
            if (rel >= MinReleasesPerFrame && Stopwatch.GetTimestamp() + (long)(L.ReleasePredict / MsPerTick) > deadline)
                break;
            _releasing.RemoveAt(_releasing.Count - 1);
            ReleaseNow(s);
            rel++;
        }
        // 3. new builds, most important first
        while (_prepared.Count > 0)
        {
            int best = -1;
            float bs = float.MaxValue;
            for (int k = 0; k < _prepared.Count; k++)
            if (_prepared[k].Score < bs && _prepared[k].Layer.Enabled)
            {
                bs = _prepared[k].Score;
                best = k;
            }
            if (best < 0)
                break;
            var s = _prepared[best];
            long now = Stopwatch.GetTimestamp();
            if (built && now + (long)(s.Layer.BuildPredict / MsPerTick) > deadline)
                break;
            _prepared[best] = _prepared[^1];
            _prepared.RemoveAt(_prepared.Count - 1);
            SetPhase(s, ChunkPhase.Building);
            built = true;
            if (!RunBuild(s, deadline))
                _building.Add(s);
        }
    }

    /// <summary>One Build call; true when the build finished (the slot moved on to Uploading / Ready).</summary>
    private bool RunBuild(ChunkSlot s, long deadline)
    {
        var L = s.Layer;
        long t0 = Stopwatch.GetTimestamp();
        bool done;
        s.EverBuilt = true;
        try
        {
            done = s.RunBuild(new StreamBuild(s, deadline));
        }
        catch (Exception e) { Fault(L, $"build {s.Chunk}", e); L.Stats.Faults++; done = true; }
        double ms = (Stopwatch.GetTimestamp() - t0) * MsPerTick;
        L.Stats.FrameMs += ms;
        if (!done)
        {
            s.BuildSlices++;
            L.Stats.Slices++;
            return false;
        }
        L.Stats.Builds++;
        // the estimate is per finished build, slices included in their last frame's cost (a sliced build is cut to fit)
        if (L.BuildEst < 0)
        {
            L.BuildEst = ms;
            L.BuildDev = ms * 0.5;
        }
        else
        {
            L.BuildDev = L.BuildDev * 0.875 + Math.Abs(ms - L.BuildEst) * 0.125;
            L.BuildEst = L.BuildEst * 0.875 + ms * 0.125;
        }
        L.Stats.BuildMsAvg = L.Stats.BuildMsAvg == 0 ? ms : L.Stats.BuildMsAvg * 0.9 + ms * 0.1;
        if (ms > L.Stats.BuildMsMax)
            L.Stats.BuildMsMax = ms;
        if (s.FenceCount > 0 && !s.FencesDone())
        {
            SetPhase(s, ChunkPhase.Uploading);
            _uploading.Add(s);
        }
        else
            MakeReady(s);
        return true;
    }

    private void CheckFences()
    {
        for (int k = _uploading.Count - 1; k >= 0; k--)
        {
            var s = _uploading[k];
            if (!s.FencesDone())
                continue;
            _uploading[k] = _uploading[^1];
            _uploading.RemoveAt(_uploading.Count - 1);
            MakeReady(s);
        }
    }

    /// <summary>Shown: Ready callback; a replacement takes its chunk's place and the old version is released in the same frame.</summary>
    private void MakeReady(ChunkSlot s)
    {
        var L = s.Layer;
        SetPhase(s, ChunkPhase.Ready);
        try
        {
            s.RunReady();
        }
        catch (Exception e) { Fault(L, $"ready {s.Chunk}", e); L.Stats.Faults++; }
        if (s.Replaces == null)
        {
            // a fresh chunk whose wanted LOD moved on while it was being made (or invalidated meanwhile): its next version now
            if (s.WantLod != s.Chunk.Lod || s.Rebuild)
                StartReplacement(s, s.WantLod);
            return;
        }
        if (s.Replaces is { } old)
        {
            s.Replaces = null;
            old.ReplacedBy = null;
            L.Slots[s.Chunk.Key] = s;
            L.Stats.Swaps++;
            s.WantLod = old.WantLod;
            s.ScanStamp = old.ScanStamp;
            s.Rebuild = old.Rebuild;
            s.Score = old.Score;
            if (old.Phase is ChunkPhase.Ready or ChunkPhase.Uploading or ChunkPhase.Building)
            {
                if (old.Phase == ChunkPhase.Uploading)
                    _uploading.Remove(old);
                if (old.Phase == ChunkPhase.Building)
                    _building.Remove(old);
                SetPhase(old, ChunkPhase.Releasing);
                ReleaseNow(old);           // same frame: never both shown, never none
            }
            // the wanted LOD moved on (or the chunk was invalidated again) while this version was being made: next one now
            if (s.WantLod != s.Chunk.Lod || s.Rebuild)
                StartReplacement(s, s.WantLod);
        }
    }

    private void ReleaseNow(ChunkSlot s)
    {
        var L = s.Layer;
        long t0 = Stopwatch.GetTimestamp();
        if (s.EverBuilt)
            try
            {
                s.RunRelease();
            }
            catch (Exception e) { Fault(L, $"release {s.Chunk}", e); L.Stats.Faults++; }
        double ms = (Stopwatch.GetTimestamp() - t0) * MsPerTick;
        L.Stats.FrameMs += ms;
        if (L.ReleaseEst < 0)
        {
            L.ReleaseEst = ms;
            L.ReleaseDev = ms * 0.5;
        }
        else
        {
            L.ReleaseDev = L.ReleaseDev * 0.875 + Math.Abs(ms - L.ReleaseEst) * 0.125;
            L.ReleaseEst = L.ReleaseEst * 0.875 + ms * 0.125;
        }
        L.Stats.ReleaseMsAvg = L.ReleaseEst;
        if (s.EverBuilt)
            L.Stats.Releases++;
        if (L.Slots.TryGetValue(s.Chunk.Key, out var cur) && cur == s)
            L.Slots.Remove(s.Chunk.Key);
        Recycle(s);
    }

    private void RunUpdates(float dt)
    {
        foreach (var L in _layers)
        {
            if (!L.HasUpdate)
                continue;
            foreach (var s in L.All)
            {
                if (s.Phase != ChunkPhase.Ready || !s.EverBuilt)
                    continue;
                float near = float.MaxValue;
                for (int f = 0; f < _focusCount; f++)
                {
                    if (!_foci[f].Active)
                        continue;
                    var p = _foci[f].Position;
                    float d = RectDist(s.Chunk.MinX, s.Chunk.MinZ, s.Chunk.Size, new Vector2(p.X, p.Z));
                    if (d < near)
                        near = d;
                }
                try
                {
                    L.RunUpdate(s, near, dt);
                }
                catch (Exception e) { Fault(L, $"update {s.Chunk}", e); L.Stats.Faults++; }
            }
        }
    }

    // ───────────────────────────── queries and control ─────────────────────────────

    /// <summary>Recompute the wanted set on the next <see cref="Update"/> (after a teleport, a radius change, a world edit).</summary>
    public void Rescan() => _scanDirty = true;

    /// <summary>Chunks queued, preparing, prepared, building or uploading (work left).</summary>
    public int Pending
    {
        get
        {
            int n = 0;
            foreach (var L in _layers)
            {
                var s = L.Stats;
                n += s.Queued + s.Preparing + s.Prepared + s.Building + s.Uploading;
            }
            return n;
        }
    }

    /// <summary>True when, for every enabled layer, every existing chunk within <paramref name="radius"/> (capped by the layer's
    /// radius) of focus 0 is shown (the loader waits on it with a big <see cref="BudgetMs"/>).</summary>
    public bool Ready(float radius)
    {
        if (_focusCount == 0)
            return true;
        var p = _foci[0].Position;
        foreach (var L in _layers)
        {
            if (!L.Enabled)
                continue;
            float R = MathF.Min(radius, L.Radius), S = L.ChunkSize;
            int i0 = (int)MathF.Floor((p.X - R) / S), i1 = (int)MathF.Floor((p.X + R) / S), j0 = (int)MathF.Floor((p.Z - R) / S), j1 = (int)MathF.Floor((p.Z + R) / S);
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    if (RectDist(i * S, j * S, S, new Vector2(p.X, p.Z)) > R)
                        continue;
                    if (L.Exists != null && !L.Exists(i, j))
                        continue;
                    if (!L.Slots.TryGetValue(StreamChunk.Pack(i, j), out var s))
                        return false;
                    bool shown = s.Phase == ChunkPhase.Ready || s.Replaces?.Phase == ChunkPhase.Ready;
                    if (!shown)
                        return false;
                }
        }
        return true;
    }

    /// <summary>Re-make the chunks of <paramref name="layerId"/> (null = every layer) touching the world rectangle (after a
    /// terrain edit): shown chunks are prepared again at <c>Version + 1</c> and swapped in when ready (no hole); queued ones
    /// will read the new data anyway; running prepares are cancelled and requeued.</summary>
    public void Invalidate(string? layerId, float x0, float z0, float x1, float z1)
    {
        foreach (var L in _layers)
        {
            if (layerId != null && L.Id != layerId)
                continue;
            float S = L.ChunkSize;
            int i0 = (int)MathF.Floor(x0 / S), i1 = (int)MathF.Floor(x1 / S), j0 = (int)MathF.Floor(z0 / S), j1 = (int)MathF.Floor(z1 / S);
            for (int j = j0; j <= j1; j++)
                for (int i = i0; i <= i1; i++)
                {
                    if (!L.Slots.TryGetValue(StreamChunk.Pack(i, j), out var s))
                        continue;
                    if (s.ReplacedBy is { } rep)
                    {
                        s.ReplacedBy = null;
                        rep.Replaces = null;
                        DropDetached(rep);
                    }
                    switch (s.Phase)
                    {
                        case ChunkPhase.Preparing:
                            Interlocked.Increment(ref s.CancelGen);
                            Jobs.Cancel(s.Job);
                            s.Requeue = true;
                            BumpVersion(s);
                            break;
                        case ChunkPhase.Prepared:
                            _prepared.Remove(s);
                            ReprepPayload(s);
                            BumpVersion(s);
                            SetPhase(s, ChunkPhase.Queued);
                            _queued.Add(s);
                            _queueSorted = false;
                            break;
                        case ChunkPhase.Queued:
                            BumpVersion(s);
                            break;
                        case ChunkPhase.Building:
                        case ChunkPhase.Uploading:
                        case ChunkPhase.Ready:
                            s.Rebuild = true;
                            if (s.Phase == ChunkPhase.Ready)
                                StartReplacement(s, s.WantLod);
                            break;
                    }
                }
        }
    }
    private static void BumpVersion(ChunkSlot s) => s.Chunk = new StreamChunk(s.Chunk.X, s.Chunk.Z, s.Chunk.Size, s.Chunk.Lod, s.Chunk.Version + 1);

    /// <summary>Release every chunk of every layer now (a new world); waits for running prepares to finish.</summary>
    public void Clear()
    {
        foreach (var L in _layers)
            ClearLayer(L);
        _queued.Clear();
        _qHead = 0;
        _scanDirty = true;
    }

    private void ClearLayer(StreamLayer L)
    {
        for (int k = L.All.Count - 1; k >= 0; k--)
        if (k < L.All.Count && L.All[k].Replaces == null)
            DropChunk(L.All[k]);
        // running prepares: cancelled above; wait for them so their payloads come back
        for (int k = _preparing.Count - 1; k >= 0; k--)
        {
            var s = _preparing[k];
            if (s.Layer != L)
                continue;
            s.Job.Complete();
        }
        Collect();
        for (int k = _releasing.Count - 1; k >= 0; k--)
        {
            var s = _releasing[k];
            if (s.Layer != L)
                continue;
            _releasing.RemoveAt(k);
            ReleaseNow(s);
        }
        L.Slots.Clear();
    }

    /// <summary>One line per layer (the dev HUD, logs).</summary>
    public string Describe()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"[stream {Name}] {FrameMs:F2} ms (max {FrameMsMax:F2}) · in flight {InFlight} · over budget {OverBudgetFrames}/{Frames} · scans {Scans}");
        foreach (var L in _layers)
            sb.Append($"\n  {L.Id} ({L.ChunkSize:0} m, r {L.Radius:0}): {L.Stats}");
        return sb.ToString();
    }

    private static int s_faultLogs;
    internal static void Fault(StreamLayer L, string what, Exception e)
    {
        if (Interlocked.Increment(ref s_faultLogs) <= 16)
            Console.Error.WriteLine($"[stream {L.Id}] {what} threw: {e}");
    }
}

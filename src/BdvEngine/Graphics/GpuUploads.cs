// [wyrdmark-streaming] Budgeted GPU uploads for streamed content: meshes / textures / texture-array layers / custom GPU writes
// prepared off-thread are queued and uploaded on the main thread once per frame (after the game's tick, before rendering)
// within a millisecond + byte budget; each upload hands out a GpuFence the streamer waits on before showing a chunk.
// Doc: docs/native/streaming.md §4. Gate: tools/check_streaming.cs (GPU part).
using System.Diagnostics;
using System.Runtime.CompilerServices;
using BdvEngine.Streaming;

namespace BdvEngine;

/// <summary>
/// [wyrdmark-streaming] The engine's upload queue for streamed data.
/// <code>
/// var mesh = new Mesh(verts, idx);              // CPU-only: fine on a worker thread (a streaming Prepare)
/// GpuFence f = GpuUploads.Mesh(mesh);           // main thread: queued
/// build.Await(f);                               // StreamLayer Build: the chunk is shown once uploaded
/// </code>
/// The engine calls <see cref="Pump"/> once per frame after the game's tick (and after <see cref="EngineFrame.End"/>, where an
/// attached <see cref="WorldStreamer"/> builds). It uploads queued items — lower <c>priority</c> first, FIFO within one —
/// until <see cref="BudgetMs"/> or <see cref="BudgetBytes"/> is reached; the first item of a frame always goes (nothing
/// starves; an item bigger than the budget takes a frame of its own). Main thread only. A queued mesh drawn before its turn
/// uploads at that draw as before (lazy upload): hide streamed content until its fence is done (NodeStreamLayer does).
/// </summary>
public static class GpuUploads
{
    /// <summary>Main-thread milliseconds per frame spent uploading (after the first item).</summary>
    public static double BudgetMs = 1.5;
    /// <summary>Bytes per frame (after the first item).</summary>
    public static long BudgetBytes = 24L << 20;
    /// <summary>Upload at once when queued (tests, tools; loaders that want everything now).</summary>
    public static bool Immediate;

    // ── stats (plain fields) ──
    public static int Queued => _count;
    public static long QueuedBytes;
    /// <summary>Last frame: ms, bytes, items uploaded; the max ms seen; frames over budget (> BudgetMs + 0.25 after the first item).</summary>
    public static double LastMs, MaxMs;
    public static long LastBytes, TotalBytes, TotalItems, Cancelled, OverBudgetFrames, Frames;
    public static int LastItems;

    private enum Kind : byte
    {
        Mesh, Texture, Layer, Custom, TextureInto, LayerF, MeshVerts, Layers
    }
    private struct Item
    {
        public long Id; public Kind K; public object? Obj; public object? State; public Action<object?>? Fn; public long Bytes;
        public int A, B, C, D, E; public bool Flag; public TextureOptions? Opts; public Action<Texture>? Done;
    }
    private const int Buckets = 4;
    private static readonly Item[][] _q = { new Item[64], new Item[64], new Item[64], new Item[64] };
    private static readonly int[] _head = new int[Buckets], _n = new int[Buckets];
    private static int _count;
    private static long _nextId = 1;
    private static readonly Dictionary<long, int> _pending = new();   // queued ids (a fence is done when its id is not here)
    private static int _mainThread = -1;

    [ModuleInitializer]
    internal static void Install() => GpuFence.Resolver = IsDone;   // [wyrdmark-streaming] Core's fences resolve here

    /// <summary>Queue <paramref name="mesh"/>'s upload (vertices, indices, custom attributes). Already uploaded → a done fence.</summary>
    public static GpuFence Mesh(Mesh mesh, int priority = 1)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (mesh.IsUploaded || mesh.IsDisposed)
            return GpuFence.Done;
        // a shared mesh (one model's mesh used by many chunks) is queued once: later requests get the same fence
        if (_meshQueued.TryGetValue(mesh, out long id) && _pending.ContainsKey(id))
            return new GpuFence(id);
        var f = Push(new Item { K = Kind.Mesh, Obj = mesh, Bytes = mesh.UploadBytes }, priority);
        if (f.Id != 0)
            _meshQueued[mesh] = f.Id;
        return f;
    }
    private static readonly Dictionary<Mesh, long> _meshQueued = new(ReferenceEqualityComparer.Instance);

    /// <summary>Queue the re-upload of a pooled mesh whose vertex array was rewritten in place on a worker (same layout and
    /// count: <see cref="BdvEngine.Mesh.VerticesChanged"/>); a mesh never uploaded gets its first upload. Allocation-free
    /// streaming of per-chunk meshes: fixed-size tiles from a pool, no new arrays, no new GPU buffers.</summary>
    public static GpuFence MeshVertices(Mesh mesh, int priority = 1)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        if (mesh.IsDisposed)
            return GpuFence.Done;
        return Push(new Item { K = Kind.MeshVerts, Obj = mesh, Bytes = mesh.UploadBytes }, priority);
    }

    /// <summary>Queue <c>texture.Upload(w, h, rgba, options)</c> into an existing texture (made blank now so materials can
    /// reference it: a streamed GLB's textures, decoded on a worker).</summary>
    public static GpuFence TextureInto(Texture texture, int width, int height, byte[] rgba, TextureOptions options, int priority = 1)
    {
        ArgumentNullException.ThrowIfNull(texture);
        ArgumentNullException.ThrowIfNull(rgba);
        long bytes = (long)width * height * 4 * (options.Mipmaps ? 4 : 3) / 3;
        return Push(new Item { K = Kind.TextureInto, Obj = texture, State = rgba, A = width, B = height, Opts = options, Bytes = bytes }, priority);
    }

    /// <summary>Queue <c>Texture.Create(name, w, h, rgba, options)</c>; <paramref name="done"/> gets the texture (main thread).</summary>
    public static GpuFence Texture(string name, int width, int height, byte[] rgba, TextureOptions? options, Action<Texture> done, int priority = 1, bool register = false)
    {
        ArgumentNullException.ThrowIfNull(rgba);
        ArgumentNullException.ThrowIfNull(done);
        long bytes = (long)width * height * 4 * ((options?.Mipmaps ?? true) ? 4 : 3) / 3;
        return Push(new Item { K = Kind.Texture, Obj = name, State = rgba, A = width, B = height, Opts = options, Done = done, Flag = register, Bytes = bytes }, priority);
    }

    /// <summary>Queue <c>array.UpdateLayer(layer, x, y, w, h, rgba, mipmaps)</c> (a streamed tile into a texture array).</summary>
    public static GpuFence TextureLayer(Texture array, int layer, int x, int y, int w, int h, byte[] rgba, bool regenerateMipmaps = true, int priority = 1)
    {
        ArgumentNullException.ThrowIfNull(array);
        ArgumentNullException.ThrowIfNull(rgba);
        return Push(new Item { K = Kind.Layer, Obj = array, State = rgba, A = layer, B = x, C = y, D = w, E = h, Flag = regenerateMipmaps, Bytes = (long)w * h * 4 }, priority);
    }

    /// <summary>[wyrdmark-assets] Queue whole layers [<paramref name="first"/>, first + count) of an RGBA8 texture array from
    /// layer-major <paramref name="rgba"/> (a texture array of any size streamed in within the per-frame budget: split into
    /// items of at most half <see cref="BudgetBytes"/>, mips rebuilt once after the last). One fence for all of them.</summary>
    public static GpuFence TextureLayers(Texture array, int first, int count, byte[] rgba, bool regenerateMipmaps = true, int priority = 1)
    {
        ArgumentNullException.ThrowIfNull(array);
        ArgumentNullException.ThrowIfNull(rgba);
        long layerBytes = (long)array.Width * array.Height * 4;
        int per = (int)Math.Clamp(BudgetBytes / 2 / Math.Max(1, layerBytes), 1, Math.Max(1, count));
        GpuFence last = GpuFence.Done;
        for (int l = 0; l < count; l += per)
        {
            int n = Math.Min(per, count - l);
            bool lastChunk = l + n >= count;
            last = Push(new Item { K = Kind.Layers, Obj = array, State = rgba, A = first + l, B = n, C = l, Flag = regenerateMipmaps && lastChunk, Bytes = layerBytes * n }, priority);
        }
        return last;   // (FIFO within a priority: the last chunk's fence is done only after every earlier one)
    }

    /// <summary>Queue <c>array.UpdateLayer(layer, x, y, w, h, floats, mipmaps)</c> into a float texture array (height / mask tiles
    /// of a streamed terrain: <c>Texture.CreateArrayF</c>-style volumes).</summary>
    public static GpuFence TextureLayer(Texture array, int layer, int x, int y, int w, int h, float[] data, bool regenerateMipmaps = false, int priority = 1)
    {
        ArgumentNullException.ThrowIfNull(array);
        ArgumentNullException.ThrowIfNull(data);
        return Push(new Item { K = Kind.LayerF, Obj = array, State = data, A = layer, B = x, C = y, D = w, E = h, Flag = regenerateMipmaps, Bytes = (long)data.Length * 4 }, priority);
    }

    /// <summary>Queue any GPU write (storage-buffer ranges, instance pools, …): <paramref name="upload"/>(state) runs on the main
    /// thread within the budget; <paramref name="bytes"/> is what it counts against <see cref="BudgetBytes"/>.</summary>
    public static GpuFence Custom(Action<object?> upload, object? state, long bytes, int priority = 1)
    {
        ArgumentNullException.ThrowIfNull(upload);
        return Push(new Item { K = Kind.Custom, Fn = upload, State = state, Bytes = Math.Max(0, bytes) }, priority);
    }

    /// <summary>Drop a queued upload (its content was released before its turn). False when it already ran.</summary>
    public static bool Cancel(GpuFence f)
    {
        if (f.Id == 0 || !_pending.Remove(f.Id))
            return false;
        // the item stays in its ring and is skipped by Pump (its id is no longer pending)
        Cancelled++;
        return true;
    }

    internal static bool IsDone(long id) => !_pending.ContainsKey(id);

    private static GpuFence Push(Item it, int priority)
    {
        CheckThread();
        it.Id = _nextId++;
        if (Immediate)
        {
            Run(ref it);
            TotalItems++;
            TotalBytes += it.Bytes;
            return GpuFence.Done;
        }
        int p = Math.Clamp(priority, 0, Buckets - 1);
        var q = _q[p];
        if (_n[p] == q.Length)
        {
            var nq = new Item[q.Length * 2];
            for (int i = 0; i < _n[p]; i++)
                nq[i] = q[(_head[p] + i) % q.Length];
            _q[p] = q = nq;
            _head[p] = 0;
        }
        q[(_head[p] + _n[p]) % q.Length] = it;
        _n[p]++;
        _count++;
        QueuedBytes += it.Bytes;
        _pending[it.Id] = p;
        return new GpuFence(it.Id);
    }

    /// <summary>Upload queued items within the budget (the engine calls it every frame; tools call it to drain). Returns the
    /// number uploaded.</summary>
    public static int Pump() => Pump(BudgetMs, BudgetBytes);

    public static int Pump(double budgetMs, long budgetBytes)
    {
        if (_count == 0)
        {
            LastMs = 0;
            LastBytes = 0;
            LastItems = 0;
            return 0;
        }
        CheckThread();
        Frames++;
        long t0 = Stopwatch.GetTimestamp();
        long deadline = t0 + (long)(budgetMs * Stopwatch.Frequency / 1000.0);
        long bytes = 0;
        int items = 0;
        for (int p = 0; p < Buckets; p++)
        {
            var q = _q[p];
            while (_n[p] > 0)
            {
                ref var it = ref q[_head[p]];
                bool live = _pending.ContainsKey(it.Id);
                // the next item must fit: its predicted cost (this kind's measured ms per KB, mean + 2 deviations) within the deadline
                if (live && items > 0 && (bytes + it.Bytes > budgetBytes || Stopwatch.GetTimestamp() + (long)(Predict(it.K, it.Bytes) * Stopwatch.Frequency / 1000.0) >= deadline))
                    goto done;
                var item = it;
                it = default;   // free the references
                _head[p] = (_head[p] + 1) % q.Length;
                _n[p]--;
                _count--;
                QueuedBytes -= item.Bytes;
                if (!live)
                {
                    if (item.K == Kind.Mesh)
                        _meshQueued.Remove((Mesh)item.Obj!);
                    continue;
                }   // cancelled
                if (item.K == Kind.Mesh && ((Mesh)item.Obj!).IsDisposed)
                {   // released before its turn (a chunk streamed out): nothing to upload, the fence completes
                    _pending.Remove(item.Id);
                    _meshQueued.Remove((Mesh)item.Obj!);
                    Cancelled++;
                    continue;
                }
                _pending.Remove(item.Id);
                long i0 = Stopwatch.GetTimestamp();
                try
                {
                    Run(ref item);
                }
                catch (Exception e) { Console.Error.WriteLine($"[gpuuploads] {item.K} upload threw: {e}"); }
                Learn(item.K, item.Bytes, (Stopwatch.GetTimestamp() - i0) * 1000.0 / Stopwatch.Frequency, firstOfFrame: items == 0);
                bytes += item.Bytes;
                items++;
            }
        }
    done:
        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        LastMs = ms;
        LastBytes = bytes;
        LastItems = items;
        if (ms > MaxMs)
            MaxMs = ms;
        if (items > 1 && ms > budgetMs + 0.25)
            OverBudgetFrames++;
        TotalBytes += bytes;
        TotalItems += items;
        return items;
    }

    // per kind: ms per KB (mean, mean deviation) of the uploads measured so far (the first upload of a frame is not a sample
    // when it is the run's first: one-time setup)
    private static readonly double[] _kbMs = new double[8], _kbDev = new double[8];
    private static readonly bool[] _kbSeen = new bool[8];
    private static long _samples;
    private static double Predict(Kind k, long bytes)
    {
        int i = (int)k;
        if (!_kbSeen[i])
            return 0;
        double kb = Math.Max(1, bytes / 1024.0);
        return (_kbMs[i] + 2 * _kbDev[i]) * kb;
    }
    private static void Learn(Kind k, long bytes, double ms, bool firstOfFrame)
    {
        if (_samples++ == 0)
            return;   // the run's very first upload pays one-time setup (buffers, pipelines)
        int i = (int)k;
        double kb = Math.Max(1, bytes / 1024.0), r = ms / kb;
        if (!_kbSeen[i])
        {
            _kbSeen[i] = true;
            _kbMs[i] = r;
            _kbDev[i] = r * 0.5;
            return;
        }
        _kbDev[i] = _kbDev[i] * 0.875 + Math.Abs(r - _kbMs[i]) * 0.125;
        _kbMs[i] = _kbMs[i] * 0.875 + r * 0.125;
    }

    /// <summary>Upload everything queued now (a loader before its first frame, shutdown, tests).</summary>
    public static int Drain() => Pump(double.PositiveInfinity, long.MaxValue);

    private static void Run(ref Item it)
    {
        switch (it.K)
        {
            case Kind.Mesh:
                {
                    var m = (Mesh)it.Obj!;
                    _meshQueued.Remove(m);
                    m.Upload();
                    break;
                }
            case Kind.TextureInto:
                ((Texture)it.Obj!).Upload(it.A, it.B, (byte[])it.State!, it.Opts!);
                break;
            case Kind.Texture:
                {
                    var t = BdvEngine.Texture.Create((string)it.Obj!, it.A, it.B, (byte[])it.State!, it.Opts, it.Flag);
                    it.Done!(t);
                    break;
                }
            case Kind.Layer:
                ((Texture)it.Obj!).UpdateLayer(it.A, it.B, it.C, it.D, it.E, (byte[])it.State!, it.Flag);
                break;
            case Kind.Custom:
                it.Fn!(it.State);
                break;
            case Kind.MeshVerts:
                {
                    var m = (Mesh)it.Obj!;
                    if (m.IsUploaded)
                        m.VerticesChanged();
                    else
                    {
                        m.VerticesChanged();
                        m.Upload();
                    }
                    break;
                }
            case Kind.LayerF:
                ((Texture)it.Obj!).UpdateLayer(it.A, it.B, it.C, it.D, it.E, (float[])it.State!, it.Flag);
                break;
            case Kind.Layers:
                {
                    var t = (Texture)it.Obj!;
                    long lb = (long)t.Width * t.Height * 4;
                    t.SetLayers(it.A, it.B, ((byte[])it.State!).AsSpan((int)(lb * it.C), (int)(lb * it.B)), it.Flag);
                    break;
                }
        }
    }

    private static void CheckThread()
    {
        int id = Environment.CurrentManagedThreadId;
        if (_mainThread < 0)
            _mainThread = id;
        else if (_mainThread != id)
            throw new InvalidOperationException("GpuUploads: main thread only (queue in a streaming Build, not in Prepare)");
    }

    /// <summary>Forget everything queued (a new world; the content was released). Their fences read done.</summary>
    public static void Clear()
    {
        for (int p = 0; p < Buckets; p++)
        {
            Array.Clear(_q[p]);
            _head[p] = _n[p] = 0;
        }
        _count = 0;
        QueuedBytes = 0;
        _pending.Clear();
        _meshQueued.Clear();
    }
}

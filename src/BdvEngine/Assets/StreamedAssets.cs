// [wyrdmark-streaming] Streamed model assets: GLBs (the TS game's exported assets, wyrdmark/port-assets/) decoded on graph
// workers, instantiated on the main thread with their GPU uploads fenced, shared by every chunk that uses them, refcounted
// and evicted after a linger. Doc: docs/native/streaming.md §5.
using System.Diagnostics;

namespace BdvEngine;

/// <summary>[wyrdmark-streaming] One streamed model file. <see cref="Job"/> decodes it (worker); <see cref="Instantiate"/> makes a
/// node tree from it (main), sharing its meshes / materials / textures with every other instance.</summary>
public sealed class StreamedAsset
{
    public string Path
    {
        get;
    }
    /// <summary>The decode job (a Prepare that needs the model waits on it: <c>asset.Job.Complete()</c> helps run it).</summary>
    public JobHandle Job
    {
        get; internal set;
    }
    /// <summary>Set when the decode finished (null + <see cref="Error"/> when it failed).</summary>
    public GlbDecoded? Glb
    {
        get; internal set;
    }
    public Exception? Error
    {
        get; internal set;
    }
    public bool IsDecoded => Volatile.Read(ref _done) && Glb != null;
    public bool Failed => Volatile.Read(ref _done) && Glb == null;
    /// <summary>Holders (main thread: <see cref="AddRef"/> / <see cref="Release"/>). At 0 for <see cref="StreamedAssets.LingerSeconds"/>
    /// the asset is evicted (its meshes disposed); a later request decodes it again.</summary>
    public int RefCount
    {
        get; private set;
    }
    public int Instances
    {
        get; private set;
    }
    /// <summary>[wyrdmark-assets] Evicted from the cache (its meshes disposed): request the path again for a fresh decode.</summary>
    public bool Evicted
    {
        get; internal set;
    }
    internal bool _done;
    internal long ZeroSince = -1;
    internal Func<GlbDecoded>? Decoder;   // [wyrdmark-assets] a pack's decode (bake cache, load options); null = GlbLoader.Decode(Path)
    internal StreamedAsset(string path)
    {
        Path = path;
    }

    public void AddRef()
    {
        RefCount++;
        ZeroSince = -1;
    }
    public void Release()
    {
        if (RefCount > 0 && --RefCount == 0)
            ZeroSince = Stopwatch.GetTimestamp();
    }

    /// <summary>Main thread: the model's node tree (WORLD placement is the caller's). Waits for the decode if it is still running
    /// (helping). Uploads not done yet go to <paramref name="fences"/>: await them before showing the node.</summary>
    public SimObject Instantiate(Func<int> nextId, List<GpuFence>? fences = null)
    {
        if (!Volatile.Read(ref _done))
            Job.Complete();
        if (Glb == null)
            throw new InvalidOperationException($"[assets] {Path} failed to decode: {Error?.Message}");
        Instances++;
        return GlbLoader.Instantiate(Glb, nextId, fences);
    }
}

/// <summary>
/// [wyrdmark-streaming] The streamed-asset cache.
/// <code>
/// var tree = StreamedAssets.Request(manifest["fir_lod0"].Glb);     // any thread: decode queued once (Low priority)
/// // Prepare (worker):  tree.Job.Complete();  … read tree.Glb …       (or just let Build wait)
/// // Build (main):      tree.AddRef(); var fs = new List&lt;GpuFence&gt;(); var n = tree.Instantiate(nextId, fs); foreach (var f in fs) b.Await(f);
/// // Release (main):    tree.Release();
/// </code>
/// A model referenced by many chunks is decoded once, uploaded once and drawn as one shared mesh (instancing applies).
/// </summary>
public static class StreamedAssets
{
    /// <summary>An asset nobody holds is evicted after this long (s): a chunk streamed out and back in soon reuses it.</summary>
    public static double LingerSeconds = 20;
    public static long Decodes, Evictions, DecodeFailures;
    public static double DecodeMsTotal;

    private static readonly Dictionary<string, StreamedAsset> _cache = new(StringComparer.Ordinal);
    private static readonly object _lock = new();
    private static readonly Action<object?> s_decode = static o =>
    {
        var a = (StreamedAsset)o!;
        try
        {
            a.Glb = a.Decoder != null ? a.Decoder() : GlbLoader.Decode(a.Path);
            lock (_lock)
            {
                Decodes++;
                DecodeMsTotal += a.Glb.DecodeMs;
            }
        }
        catch (Exception e) { a.Error = e; lock (_lock) DecodeFailures++; Console.Error.WriteLine($"[assets] decode {a.Path} failed: {e.Message}"); }
        Volatile.Write(ref a._done, true);
    };
    private static bool _hooked;

    /// <summary>The asset for <paramref name="path"/> (any thread); its decode is queued the first time.</summary>
    public static StreamedAsset Request(string path, JobPriority priority = JobPriority.Low) => Request(path, priority, null);

    /// <summary>[wyrdmark-assets] <see cref="Request(string, JobPriority)"/> with the decode to run (an <see cref="AssetPack"/>'s:
    /// bake cache + load options). The first request of a path decides how it decodes.</summary>
    public static StreamedAsset Request(string path, JobPriority priority, Func<GlbDecoded>? decode)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(path, out var a))
                return a;
            a = new StreamedAsset(path) { Decoder = decode };
            _cache[path] = a;
            a.Job = Jobs.Run(s_decode, a, priority: priority);
            if (!_hooked)
            {
                _hooked = true;
                EngineFrame.End += Collect;
            }
            return a;
        }
    }

    public static int Count
    {
        get
        {
            lock (_lock)
                return _cache.Count;
        }
    }
    /// <summary>CPU bytes held by decoded assets (vertex arrays until released, decoded texels).</summary>
    public static long Bytes
    {
        get
        {
            lock (_lock)
            {
                long b = 0;
                foreach (var a in _cache.Values)
                    b += a.Glb?.Bytes ?? 0;
                return b;
            }
        }
    }

    private static readonly List<string> _evict = new();
    /// <summary>Evict assets held by nobody for <see cref="LingerSeconds"/> (main thread; runs at every engine frame end).</summary>
    public static void Collect()
    {
        long now = Stopwatch.GetTimestamp(), linger = (long)(LingerSeconds * Stopwatch.Frequency);
        lock (_lock)
        {
            foreach (var (k, a) in _cache)
                if (a.RefCount == 0 && a.ZeroSince >= 0 && now - a.ZeroSince > linger && Volatile.Read(ref a._done))
                    _evict.Add(k);
            foreach (var k in _evict)
            {
                var a = _cache[k];
                _cache.Remove(k);
                if (a.Glb != null)
                foreach (var m in a.Glb.AllMeshes)
                    m.Dispose();
                a.Evicted = true;   // [wyrdmark-assets]
                Evictions++;
            }
            _evict.Clear();
        }
    }
}

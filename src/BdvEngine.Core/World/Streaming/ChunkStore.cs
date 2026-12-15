// [wyrdmark-streaming] ChunkStore: versioned binary per-chunk persistence for a world regenerated from its seed — only what
// players changed is stored (records, removed-instance bitsets, terrain edit tiles, …), per chunk and per named section,
// in region files committed atomically by a manifest written on a background thread. Doc: docs/native/streaming.md §3.
// Gate: tools/check_streaming.cs (store part).
using System.Buffers;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace BdvEngine.Streaming;

/// <summary>[wyrdmark-streaming] Options of a new store (an existing store keeps what its manifest says, except
/// <see cref="Schema"/>, which is the game's current one: a lower stored schema runs <see cref="ChunkStore.SchemaUpgrades"/>).</summary>
public sealed class ChunkStoreOptions
{
    /// <summary>The game's save schema (whole-store migrations).</summary>
    public int Schema = 1;
    /// <summary>World seed (written in the manifest; the store never interprets it).</summary>
    public long Seed;
    /// <summary>Chunk edge (m): only recorded (callers address chunks by index), so tools can map chunks to the world.</summary>
    public float ChunkSize = 64;
    /// <summary>Chunks per region file edge (32 → a region of 32 × 32 chunks; a 10 km world of 64 m chunks has ≤ 25 regions).</summary>
    public int RegionChunks = 32;
    /// <summary>Brotli-compress chunk blobs larger than <see cref="CompressMinBytes"/> when it saves ≥ 12 %.</summary>
    public bool Compress = true;
    public int CompressMinBytes = 192;
}

/// <summary>[wyrdmark-streaming] One registered section kind (a name → a small id on disk, a current version, migration steps).</summary>
public sealed class ChunkSection
{
    public readonly string Name;
    public int Version
    {
        get; internal set;
    }
    internal int Id;
    internal readonly SortedDictionary<int, ChunkMigrateFn> Steps = new();
    internal ChunkSection(string name, int id, int version)
    {
        Name = name;
        Id = id;
        Version = version;
    }
    /// <summary>Upgrade bytes written at <paramref name="fromVersion"/> to <c>fromVersion + 1</c> (steps chain on read).</summary>
    public ChunkSection Migrate(int fromVersion, ChunkMigrateFn step)
    {
        Steps[fromVersion] = step;
        return this;
    }
}

/// <summary>Read the old bytes (<c>src</c>, at the step's from-version), write the next version into <c>dst</c>.</summary>
public delegate void ChunkMigrateFn(ref ChunkReader src, ChunkWriter dst);
public delegate void ChunkWriteFn(ChunkWriter w);

/// <summary>[wyrdmark-streaming] The result of <see cref="ChunkStore.SaveAsync"/>: done when the manifest is committed.</summary>
public sealed class SaveTicket
{
    internal JobHandle Job;
    internal volatile bool Finished;
    public bool IsDone => Finished;
    /// <summary>Null when the save committed; else why it did not (the previous save is intact).</summary>
    public Exception? Error
    {
        get; internal set;
    }
    public bool Ok => Finished && Error == null;
    public int RegionsWritten
    {
        get; internal set;
    }
    public int ChunksWritten
    {
        get; internal set;
    }
    public long BytesWritten
    {
        get; internal set;
    }
    /// <summary>Main-thread snapshot time / background write time (ms).</summary>
    public double SnapshotMs
    {
        get; internal set;
    }
    public double WriteMs
    {
        get; internal set;
    }
    public void Wait()
    {
        while (!Finished)
            Job.Complete();
    }
}

/// <summary>
/// [wyrdmark-streaming] Versioned binary per-chunk deltas over a regenerated world.
/// <code>
/// var store = ChunkStore.Open(dir, new ChunkStoreOptions { Schema = 2, Seed = seed, ChunkSize = 64 });
/// store.Section("recs", 2).Migrate(1, (ref ChunkReader r, ChunkWriter w) => …);   // 1 → 2
/// store.Write(cx, cz, "recs", w => { w.VarUInt((ulong)n); … });   // main thread
/// if (store.TryRead(cx, cz, "recs", out var r)) { … }            // any thread (e.g. a streaming Prepare)
/// store.Global.Write("world", w => …);                            // world-level data
/// var t = store.SaveAsync();   …   t.Wait();                      // background, atomic
/// </code>
/// A chunk that was never written is pristine (the generator's output). On disk: <c>manifest.bin</c> (the commit point:
/// header, section table, global sections, region list with generations, CRC) + region files
/// <c>r.&lt;rx&gt;.&lt;rz&gt;.&lt;gen&gt;.bin</c> (a chunk table, then per-chunk blobs, Brotli when it pays, CRC-32 each). A save
/// writes the dirty regions under NEW generation names, fsyncs them, then replaces the manifest atomically
/// (write-temp + fsync + rename; the previous one is kept as <c>manifest.prev</c>); old generations are deleted after the
/// commit. A crash at any point leaves the previous save loadable; files no manifest references are removed at open.
/// </summary>
public sealed class ChunkStore : IDisposable
{
    private const uint ManifestMagic = 0x57564442;   // "BDVW"
    private const uint RegionMagic = 0x52564442;     // "BDVR"
    private const ushort FormatVersion = 1;

    public string DirectoryPath
    {
        get;
    }
    public int Schema
    {
        get; private set;
    }
    /// <summary>The schema the store was saved with (before <see cref="SchemaUpgrades"/>).</summary>
    public int StoredSchema
    {
        get; private set;
    }
    public long Seed
    {
        get; set;
    }
    public float ChunkSize
    {
        get;
    }
    public int RegionChunks
    {
        get;
    }
    public bool Compress = true;
    public int CompressMinBytes = 192;
    /// <summary>Completed saves since open; the last one's numbers.</summary>
    public long Saves
    {
        get; private set;
    }
    public SaveTicket? LastSave
    {
        get; private set;
    }
    /// <summary>Chunks whose blob failed its CRC or did not decode ("rx,rz:cx,cz why"): treated as pristine.</summary>
    public readonly List<string> Corrupt = new();
    /// <summary>World-level sections (keys, time, ids, the free data of systems).</summary>
    public readonly ChunkGlobal Global;

    private readonly object _lock = new();
    private readonly Dictionary<string, ChunkSection> _sections = new();
    private readonly List<ChunkSection> _byId = new();
    private readonly Dictionary<long, Entry> _chunks = new();          // loaded or written chunks
    private readonly Dictionary<long, Region> _regions = new();        // regions on disk (by region key)
    private readonly Dictionary<long, HashSet<long>> _dirtyRegions = new();   // region → its dirty chunk keys (a save visits only those)
    private void MarkDirtyLocked(int cx, int cz)
    {
        long rk = RegionKeyOf(cx, cz);
        if (!_dirtyRegions.TryGetValue(rk, out var set))
            _dirtyRegions[rk] = set = new HashSet<long>();
        set.Add(Key(cx, cz));
    }
    private Entry _global = new();
    private bool _globalDirty;
    private JobHandle _saveChain;
    private uint _nextGen = 1;
    private bool _disposed;

    private sealed class Sect
    {
        public int Id; public int Version; public byte[] Data = Array.Empty<byte>();
    }
    private sealed class Entry
    {
        public Sect[] S = Array.Empty<Sect>(); public int N;
        public bool Dirty; public int Edits;     // Edits: bumped by every write (a save clears Dirty only if unchanged since its snapshot)
    }
    private sealed class Region
    {
        public int Rx, Rz; public uint Gen;
        public Dictionary<int, (long Off, int Len, int Raw, uint Crc, byte Flags)>? Table;   // loaded lazily
        public string File(string dir) => Path.Combine(dir, $"r.{Rx}.{Rz}.{Gen}.bin");
    }

    private ChunkStore(string dir, ChunkStoreOptions o)
    {
        DirectoryPath = dir;
        Schema = o.Schema;
        StoredSchema = o.Schema;
        Seed = o.Seed;
        ChunkSize = o.ChunkSize;
        RegionChunks = Math.Clamp(o.RegionChunks, 1, 256);
        Compress = o.Compress;
        CompressMinBytes = o.CompressMinBytes;
        Global = new ChunkGlobal(this);
    }

    /// <summary>Open the store in <paramref name="dir"/> (made when missing): the manifest is read (falling back to
    /// <c>manifest.prev</c> when it is unreadable), files it does not reference are removed (a save interrupted by a crash).</summary>
    // [wyrdmark-editor] the stores open in this process (tools: the editor's Streaming panel lists them)
    private static readonly List<WeakReference<ChunkStore>> s_open = new();
    private static readonly object s_openLock = new();
    /// <summary>[wyrdmark-editor] Every store opened in this process and not disposed.</summary>
    public static IReadOnlyList<ChunkStore> OpenStores
    {
        get
        {
            lock (s_openLock)
            {
                var res = new List<ChunkStore>();
                foreach (var w in s_open)
                if (w.TryGetTarget(out var s) && !s._disposed)
                    res.Add(s);
                return res;
            }
        }
    }
    /// <summary>[wyrdmark-editor] Disposed (closed) already.</summary>
    public bool IsDisposed => _disposed;

    public static ChunkStore Open(string dir, ChunkStoreOptions? options = null, Action<ChunkStore, int, int>? schemaUpgrade = null)
    {
        options ??= new ChunkStoreOptions();
        Directory.CreateDirectory(dir);
        string man = Path.Combine(dir, "manifest.bin"), prev = Path.Combine(dir, "manifest.prev");
        ChunkStore? s = null;
        Exception? why = null;
        foreach (var f in new[] { man, prev })
        {
            if (!File.Exists(f))
                continue;
            try
            {
                s = ReadManifest(dir, f, options);
                break;
            }
            catch (Exception e) { why = e; Console.Error.WriteLine($"[chunkstore] {Path.GetFileName(f)} unreadable ({e.Message}){(f == man ? ": trying manifest.prev" : "")}"); }
        }
        if (s == null && why != null && File.Exists(man))
            throw new IOException($"[chunkstore] no readable manifest in {dir}", why);
        s ??= new ChunkStore(dir, options);
        s.RemoveUnreferenced();
        lock (s_openLock)
        {
            s_open.RemoveAll(w => !w.TryGetTarget(out var o) || o._disposed);
            s_open.Add(new WeakReference<ChunkStore>(s));
        }   // [wyrdmark-editor]
        if (s.StoredSchema < options.Schema)
        {
            int from = s.StoredSchema;
            s.Schema = options.Schema;
            s.SchemaUpgrades?.Invoke(s, from, options.Schema);
            schemaUpgrade?.Invoke(s, from, options.Schema);
            s._globalDirty = true;
        }
        return s;
    }

    /// <summary>Whole-store migration hook (stored schema, current schema), run by <see cref="Open"/> (pass it there) — e.g.
    /// rewrite every chunk's records after a format change. Section-level versions (<see cref="Section"/>) cover most cases.</summary>
    public Action<ChunkStore, int, int>? SchemaUpgrades;

    // ───────────────────────────── sections ─────────────────────────────

    /// <summary>Register (or get) section <paramref name="name"/> at its current <paramref name="version"/> (≥ 1). Older stored
    /// versions are upgraded on read through the <see cref="ChunkSection.Migrate"/> steps.</summary>
    public ChunkSection Section(string name, int version = 1)
    {
        lock (_lock)
        {
            if (_sections.TryGetValue(name, out var s))
            {
                if (version > s.Version)
                    s.Version = version;
                return s;
            }
            s = new ChunkSection(name, _byId.Count + 1, Math.Max(1, version));
            _sections[name] = s;
            _byId.Add(s);
            return s;
        }
    }
    public IEnumerable<ChunkSection> Sections
    {
        get
        {
            lock (_lock)
                return _byId.ToArray();
        }
    }

    // ───────────────────────────── chunk data ─────────────────────────────

    private static long Key(int x, int z) => ((long)x << 32) | (uint)z;
    private long RegionKeyOf(int cx, int cz) => Key(FloorDiv(cx, RegionChunks), FloorDiv(cz, RegionChunks));
    private static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);

    /// <summary>Replace section <paramref name="section"/> of chunk (cx, cz) with what <paramref name="write"/> writes (main thread
    /// or any single writer; readers on other threads see the old or the new bytes, never a mix).</summary>
    public void Write(int cx, int cz, string section, ChunkWriteFn write)
    {
        using var w = new ChunkWriter(256);
        write(w);
        Write(cx, cz, section, w.Written);
    }

    public void Write(int cx, int cz, string section, ReadOnlySpan<byte> bytes)
    {
        var sec = Section(section);
        var data = bytes.ToArray();
        lock (_lock)
        {
            var e = LoadEntryLocked(cx, cz, create: true)!;
            SetSect(e, sec.Id, sec.Version, data);
            e.Dirty = true;
            e.Edits++;
            MarkDirtyLocked(cx, cz);
        }
    }

    /// <summary>Section bytes of chunk (cx, cz), upgraded to the registered version (thread-safe; the first read of a chunk
    /// loads it from its region file).</summary>
    public bool TryRead(int cx, int cz, string section, out ChunkReader reader)
    {
        reader = default;
        if (!TryGetBytes(cx, cz, section, out var bytes, out int version))
            return false;
        reader = new ChunkReader(bytes) { Version = version };
        return true;
    }

    /// <summary>The stored bytes of a section (immutable: keep them as long as you like).</summary>
    public bool TryGetBytes(int cx, int cz, string section, out byte[] bytes, out int version)
    {
        bytes = Array.Empty<byte>();
        version = 0;
        lock (_lock)
        {
            if (!_sections.TryGetValue(section, out var sec))
                return false;
            var e = LoadEntryLocked(cx, cz, create: false);
            if (e == null)
                return false;
            for (int i = 0; i < e.N; i++)
                if (e.S[i].Id == sec.Id)
                {
                    var s = e.S[i];
                    if (s.Version < sec.Version)
                        s = UpgradeLocked(i, sec, e, cx, cz);
                    bytes = s.Data;
                    version = s.Version;
                    return true;
                }
        }
        return false;
    }

    public bool Has(int cx, int cz)
    {
        lock (_lock)
        {
            var e = LoadEntryLocked(cx, cz, false);
            return e != null && e.N > 0;
        }
    }
    public bool Has(int cx, int cz, string section) => TryGetBytes(cx, cz, section, out _, out _);

    /// <summary>Drop a section of a chunk (back to the regenerated state for that kind of data).</summary>
    public void Remove(int cx, int cz, string section)
    {
        lock (_lock)
        {
            if (!_sections.TryGetValue(section, out var sec))
                return;
            var e = LoadEntryLocked(cx, cz, false);
            if (e == null)
                return;
            for (int i = 0; i < e.N; i++)
                if (e.S[i].Id == sec.Id)
                {
                    e.S[i] = e.S[e.N - 1];
                    e.S[--e.N] = null!;
                    e.Dirty = true;
                    e.Edits++;
                    MarkDirtyLocked(cx, cz);
                    return;
                }
        }
    }
    /// <summary>Drop everything stored for a chunk.</summary>
    public void RemoveChunk(int cx, int cz)
    {
        lock (_lock)
        {
            var e = LoadEntryLocked(cx, cz, false);
            if (e == null || e.N == 0)
                return;
            for (int i = 0; i < e.N; i++)
                e.S[i] = null!;
            e.N = 0;
            e.Dirty = true;
            e.Edits++;
            MarkDirtyLocked(cx, cz);
        }
    }

    /// <summary>Every chunk that has stored data (loads every region's table; cold path — tools, migrations, map overview).</summary>
    public List<(int X, int Z)> Chunks()
    {
        var res = new List<(int, int)>();
        lock (_lock)
        {
            var seen = new HashSet<long>();
            foreach (var (k, e) in _chunks)
            {
                seen.Add(k);
                if (e.N > 0)
                    res.Add(((int)(k >> 32), (int)(uint)k));
            }
            foreach (var r in _regions.Values)
            {
                EnsureTableLocked(r);
                foreach (var li in r.Table!.Keys)
                {
                    int cx = r.Rx * RegionChunks + li % RegionChunks, cz = r.Rz * RegionChunks + li / RegionChunks;
                    if (seen.Add(Key(cx, cz)))
                        res.Add((cx, cz));
                }
            }
        }
        res.Sort();
        return res;
    }

    /// <summary>Chunks / regions with unsaved changes.</summary>
    public int DirtyRegions
    {
        get
        {
            lock (_lock)
                return _dirtyRegions.Count + (_globalDirty ? 1 : 0);
        }
    }
    public bool IsDirty => DirtyRegions > 0;

    private static void SetSect(Entry e, int id, int version, byte[] data)
    {
        for (int i = 0; i < e.N; i++)
        if (e.S[i].Id == id)
        {
            e.S[i] = new Sect { Id = id, Version = version, Data = data };
            return;
        }   // new object: readers holding the old one keep it
        if (e.N == e.S.Length)
            Array.Resize(ref e.S, Math.Max(2, e.S.Length * 2));
        e.S[e.N++] = new Sect { Id = id, Version = version, Data = data };
    }

    /// <summary>Upgrade section <paramref name="i"/> of <paramref name="e"/> to the registered version. Copy-on-write: published
    /// Sect objects never change (a save snapshot on another thread may be reading them).</summary>
    private Sect UpgradeLocked(int i, ChunkSection sec, Entry e, int cx, int cz)
    {
        var s = e.S[i];
        var data = s.Data;
        int v = s.Version;
        while (v < sec.Version)
        {
            if (!sec.Steps.TryGetValue(v, out var step))
                throw new InvalidOperationException($"[chunkstore] section '{sec.Name}': no migration from version {v} (stored) to {v + 1}");
            using var w = new ChunkWriter(data.Length + 64);
            var r = new ChunkReader(data) { Version = v };
            step(ref r, w);
            data = w.ToArray();
            v++;
        }
        var ns = new Sect { Id = s.Id, Version = v, Data = data };
        e.S[i] = ns;
        if (cx != int.MinValue)
        {
            e.Dirty = true;
            e.Edits++;
            MarkDirtyLocked(cx, cz);
        }
        else
            _globalDirty = true;
        Migrated++;
        return ns;
    }
    /// <summary>Sections upgraded through migration steps since open (they are written back by the next save).</summary>
    public long Migrated
    {
        get; private set;
    }

    private Entry? LoadEntryLocked(int cx, int cz, bool create)
    {
        long k = Key(cx, cz);
        if (_chunks.TryGetValue(k, out var e))
            return e;
        e = ReadFromDiskLocked(cx, cz);
        if (e == null && !create)
            return null;
        e ??= new Entry();
        _chunks[k] = e;
        return e;
    }

    // ───────────────────────────── disk: reading ─────────────────────────────

    private Entry? ReadFromDiskLocked(int cx, int cz)
    {
        if (!_regions.TryGetValue(RegionKeyOf(cx, cz), out var r))
            return null;
        EnsureTableLocked(r);
        int li = LocalIndex(cx, cz);
        if (!r.Table!.TryGetValue(li, out var t))
            return null;
        try
        {
            using var fs = new FileStream(r.File(DirectoryPath), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
            var stored = new byte[t.Len];
            fs.Position = t.Off;
            fs.ReadExactly(stored);
            if (Crc32.Compute(stored) != t.Crc)
            {
                ReportCorrupt(r, cx, cz, "CRC mismatch");
                return null;
            }
            byte[] raw = stored;
            if ((t.Flags & 1) != 0)
            {
                raw = new byte[t.Raw];
                if (!BrotliDecoder.TryDecompress(stored, raw, out int got) || got != t.Raw)
                {
                    ReportCorrupt(r, cx, cz, "bad compression");
                    return null;
                }
            }
            return DecodeEntry(raw);
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException)
        {
            ReportCorrupt(r, cx, cz, ex.Message);
            return null;
        }
    }

    private int LocalIndex(int cx, int cz) => (cz - FloorDiv(cz, RegionChunks) * RegionChunks) * RegionChunks + (cx - FloorDiv(cx, RegionChunks) * RegionChunks);

    private void ReportCorrupt(Region r, int cx, int cz, string why)
    {
        string line = $"{r.Rx},{r.Rz}:{cx},{cz} {why}";
        Corrupt.Add(line);
        Console.Error.WriteLine($"[chunkstore] corrupt chunk {line} — treated as pristine");
        // keep a copy of the damaged region for forensics (once)
        try
        {
            string cdir = Path.Combine(DirectoryPath, "corrupt");
            Directory.CreateDirectory(cdir);
            string dst = Path.Combine(cdir, Path.GetFileName(r.File(DirectoryPath)));
            if (!File.Exists(dst))
                File.Copy(r.File(DirectoryPath), dst);
        }
        catch { /* best effort */ }
    }

    private Entry DecodeEntry(ReadOnlySpan<byte> raw)
    {
        var rd = new ChunkReader(raw);
        int n = rd.Count();
        var e = new Entry { S = new Sect[Math.Max(1, n)] };
        for (int i = 0; i < n; i++)
        {
            int id = rd.Count(), ver = rd.Count();
            var data = rd.Bytes().ToArray();
            e.S[e.N++] = new Sect { Id = id, Version = ver, Data = data };
        }
        return e;
    }

    private void EnsureTableLocked(Region r)
    {
        if (r.Table != null)
            return;
        var table = new Dictionary<int, (long, int, int, uint, byte)>();
        try
        {
            using var fs = new FileStream(r.File(DirectoryPath), FileMode.Open, FileAccess.Read, FileShare.Read, 4096);
            Span<byte> head = stackalloc byte[20];
            fs.ReadExactly(head);
            var hr = new ChunkReader(head);
            if (hr.U32() != RegionMagic)
                throw new FormatException("not a region file");
            int fmt = hr.U16();
            int rc = hr.U16();
            int rx = hr.I32(), rz = hr.I32();
            int count = (int)hr.U32();
            if (fmt > FormatVersion || rc != RegionChunks || rx != r.Rx || rz != r.Rz || count < 0 || count > RegionChunks * RegionChunks)
                throw new FormatException("bad region header");
            var tb = new byte[count * 21];
            fs.ReadExactly(tb);
            var tr = new ChunkReader(tb);
            for (int i = 0; i < count; i++)
            {
                int li = tr.U16();
                long off = tr.U32();
                int len = (int)tr.U32(), raw = (int)tr.U32();
                uint crc = tr.U32();
                byte fl = tr.U8();
                tr.U16();
                table[li] = (off, len, raw, crc, fl);
            }
        }
        catch (Exception ex) when (ex is IOException or FormatException or UnauthorizedAccessException or EndOfStreamException)
        {
            Corrupt.Add($"{r.Rx},{r.Rz}:* {ex.Message}");
            Console.Error.WriteLine($"[chunkstore] region {r.Rx},{r.Rz} unreadable ({ex.Message}) — its chunks are treated as pristine");
        }
        r.Table = table;
    }

    private static ChunkStore ReadManifest(string dir, string file, ChunkStoreOptions o)
    {
        var bytes = File.ReadAllBytes(file);
        if (bytes.Length < 8)
            throw new FormatException("truncated");
        uint crc = BitConverter.ToUInt32(bytes, bytes.Length - 4);
        if (Crc32.Compute(bytes.AsSpan(0, bytes.Length - 4)) != crc)
            throw new FormatException("CRC mismatch");
        var r = new ChunkReader(bytes.AsSpan(0, bytes.Length - 4));
        if (r.U32() != ManifestMagic)
            throw new FormatException("not a chunk store manifest");
        int fmt = r.U16();
        if (fmt > FormatVersion)
            throw new FormatException($"format {fmt} is newer than this engine ({FormatVersion})");
        int schema = (int)r.U32();
        long seed = r.I64();
        float chunk = r.F32();
        int rc = r.U16();
        r.I64();
        r.U64();
        var s = new ChunkStore(dir, new ChunkStoreOptions { Schema = o.Schema, Seed = seed, ChunkSize = chunk, RegionChunks = rc, Compress = o.Compress, CompressMinBytes = o.CompressMinBytes });
        s.StoredSchema = schema;
        s._nextGen = r.U32();
        int ns = r.Count();
        for (int i = 0; i < ns; i++)
        {
            int id = r.Count();
            string name = r.String() ?? "";
            int ver = r.Count();
            var sec = new ChunkSection(name, id, ver);
            s._sections[name] = sec;
            while (s._byId.Count < id)
                s._byId.Add(null!);
            s._byId[id - 1] = sec;
        }
        s._global = s.DecodeEntry(r.Bytes());
        int nr = r.Count();
        for (int i = 0; i < nr; i++)
        {
            var reg = new Region { Rx = r.I32(), Rz = r.I32(), Gen = r.U32() };
            s._regions[Key(reg.Rx, reg.Rz)] = reg;
        }
        return s;
    }

    private void RemoveUnreferenced()
    {
        try
        {
            var keep = new HashSet<string>(_regions.Values.Select(r => Path.GetFileName(r.File(DirectoryPath))));
            foreach (var f in Directory.EnumerateFiles(DirectoryPath))
            {
                string n = Path.GetFileName(f);
                if (n.StartsWith("r.", StringComparison.Ordinal) && (n.EndsWith(".bin", StringComparison.Ordinal) || n.EndsWith(".tmp", StringComparison.Ordinal)) && !keep.Contains(n))
                    File.Delete(f);
                else if (n == "manifest.tmp")
                    File.Delete(f);
            }
        }
        catch (IOException) { }
    }

    // ───────────────────────────── saving ─────────────────────────────

    private sealed class Snap
    {
        public ChunkStore Store = null!;
        public SaveTicket Ticket = null!;
        public List<RegionSnap> Regions = new();
        public byte[] Global = Array.Empty<byte>();
        public List<(int Id, string Name, int Version)> SectionTable = new();
    }
    private sealed class RegionSnap
    {
        public int Rx, Rz; public uint NewGen;
        public Region? Old;                                                             // resolved at write time (an earlier save may have replaced it)
        public List<(int Li, long Key, int Edits, Sect[] S, int N)> Encode = new();   // dirty chunks (N = 0: removed)
        public HashSet<int> EncodeSet = new();                                          // every other chunk of the old file is copied as stored
    }

    /// <summary>Start a save on a background job (Low priority, after the previous save): the dirty regions and the global
    /// sections are snapshotted now (references to immutable section arrays — microseconds), written and committed in the
    /// background. Returns at once.</summary>
    public SaveTicket SaveAsync()
    {
        var t = new SaveTicket();
        long t0 = Stopwatch.GetTimestamp();
        var snap = new Snap { Store = this, Ticket = t };
        lock (_lock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(ChunkStore));
            // the global entry + section table always go into the new manifest
            snap.Global = EncodeEntry(_global.S, _global.N);
            foreach (var sec in _byId)
            if (sec != null)
                snap.SectionTable.Add((sec.Id, sec.Name, sec.Version));
            foreach (var (rk, keys) in _dirtyRegions)
            {
                int rx = (int)(rk >> 32), rz = (int)(uint)rk;
                var rs = new RegionSnap { Rx = rx, Rz = rz, NewGen = _nextGen++ };
                // the dirty chunks of the region (their section arrays: immutable Sect objects); clean ones are copied from disk
                foreach (long ck in keys)
                {
                    if (!_chunks.TryGetValue(ck, out var e) || !e.Dirty)
                        continue;
                    int cx = (int)(ck >> 32), cz = (int)(uint)ck;
                    int li = LocalIndex(cx, cz);
                    rs.EncodeSet.Add(li);
                    rs.Encode.Add((li, ck, e.Edits, e.N == 0 ? Array.Empty<Sect>() : (Sect[])e.S.Clone(), e.N));
                }
                snap.Regions.Add(rs);
            }
            _dirtyRegions.Clear();
            _globalDirty = false;
        }
        t.SnapshotMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        t.Job = Jobs.Run(s_saveBody, snap, after: _saveChain, priority: JobPriority.Low);
        _saveChain = t.Job;
        LastSave = t;
        return t;
    }

    /// <summary>Save and wait (shutdown, explicit save buttons that must confirm).</summary>
    public SaveTicket Save()
    {
        var t = SaveAsync();
        t.Wait();
        return t;
    }
    /// <summary>Wait for every save started so far.</summary>
    public void Flush()
    {
        var c = _saveChain;
        c.Complete();
        var t = LastSave;
        if (t != null)
        while (!t.IsDone)
            Thread.Yield();
    }

    private static readonly Action<object?> s_saveBody = static o => ((Snap)o!).Store.WriteSnapshot((Snap)o!);

    private void WriteSnapshot(Snap snap)
    {
        var t = snap.Ticket;
        long t0 = Stopwatch.GetTimestamp();
        var written = new List<(RegionSnap Rs, Dictionary<int, (long, int, int, uint, byte)> Table, int Chunks)>();
        var newFiles = new List<string>();
        try
        {
            lock (_lock)
            foreach (var rs in snap.Regions)
                _regions.TryGetValue(Key(rs.Rx, rs.Rz), out rs.Old);   // after earlier saves committed
            foreach (var rs in snap.Regions)
            {
                var (table, chunks, bytes, file) = WriteRegion(rs);
                if (file != null)
                    newFiles.Add(file);
                written.Add((rs, table, chunks));
                t.BytesWritten += bytes;
                t.ChunksWritten += chunks;
            }
            // the commit point: the manifest
            using (var w = new ChunkWriter(1024))
            {
                w.U32(ManifestMagic);
                w.U16(FormatVersion);
                w.U32((uint)Schema);
                w.I64(Seed);
                w.F32(ChunkSize);
                w.U16((ushort)RegionChunks);
                w.I64(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                w.U64((ulong)(Saves + 1));
                uint nextGen;
                lock (_lock)
                    nextGen = _nextGen;
                w.U32(nextGen);
                w.VarUInt((ulong)snap.SectionTable.Count);
                foreach (var (id, name, ver) in snap.SectionTable)
                {
                    w.VarUInt((ulong)id);
                    w.String(name);
                    w.VarUInt((ulong)ver);
                }
                w.Bytes(snap.Global);
                var regs = new List<(int Rx, int Rz, uint Gen)>();
                var mine = new HashSet<long>();
                foreach (var rs in snap.Regions)
                    mine.Add(Key(rs.Rx, rs.Rz));
                lock (_lock)
                foreach (var (rk, r) in _regions)
                if (!mine.Contains(rk))
                    regs.Add((r.Rx, r.Rz, r.Gen));   // as committed by earlier saves
                foreach (var (rs, table, n) in written)
                if (table.Count > 0)
                    regs.Add((rs.Rx, rs.Rz, rs.NewGen));
                regs.Sort();
                w.VarUInt((ulong)regs.Count);
                foreach (var (rx, rz, gen) in regs)
                {
                    w.I32(rx);
                    w.I32(rz);
                    w.U32(gen);
                }
                w.U32(Crc32.Compute(w.Written));
                string man = Path.Combine(DirectoryPath, "manifest.bin"), tmp = Path.Combine(DirectoryPath, "manifest.tmp"), prev = Path.Combine(DirectoryPath, "manifest.prev");
                WriteDurable(tmp, w.Written);
                if (File.Exists(man))
                    File.Copy(man, prev, overwrite: true);
                File.Move(tmp, man, overwrite: true);   // rename(2): atomic replace
                SyncDirectory(DirectoryPath);
                t.BytesWritten += w.Length;
            }
            // committed: switch the in-memory regions, clear dirty flags of what did not change since the snapshot, delete old files
            var obsolete = new List<string>();
            lock (_lock)
            {
                foreach (var (rs, table, n) in written)
                {
                    long rk = Key(rs.Rx, rs.Rz);
                    if (rs.Old != null)
                        obsolete.Add(rs.Old.File(DirectoryPath));
                    if (table.Count == 0)
                        _regions.Remove(rk);
                    else
                        _regions[rk] = new Region { Rx = rs.Rx, Rz = rs.Rz, Gen = rs.NewGen, Table = table };
                    foreach (var (li, ck, edits, _, _) in rs.Encode)
                        if (_chunks.TryGetValue(ck, out var e) && e.Edits == edits)
                            e.Dirty = false;
                }
                Saves++;
            }
            foreach (var f in obsolete)
            {
                try
                {
                    File.Delete(f);
                }
                catch (IOException) { }
            }
            t.RegionsWritten = written.Count;
        }
        catch (Exception e)
        {
            t.Error = e;
            Console.Error.WriteLine($"[chunkstore] save failed (the previous save is intact): {e.Message}");
            foreach (var f in newFiles)
            {
                try
                {
                    File.Delete(f);
                }
                catch { }
            }
            // the snapshot's regions are dirty again
            lock (_lock)
            foreach (var rs in snap.Regions)
            foreach (var en in rs.Encode)
                MarkDirtyLocked((int)(en.Key >> 32), (int)(uint)en.Key);
        }
        finally
        {
            t.WriteMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            t.Finished = true;
        }
    }

    /// <summary>Write one region file under its new generation (temp + fsync + rename). Chunks copied raw keep their stored
    /// bytes (no re-encode); encoded chunks are compressed when it pays.</summary>
    private (Dictionary<int, (long, int, int, uint, byte)> Table, int Chunks, long Bytes, string? File) WriteRegion(RegionSnap rs)
    {
        var blobs = new List<(int Li, byte[] Stored, int Raw, uint Crc, byte Flags)>();
        // the old file's other chunks, as stored (no re-encode)
        if (rs.Old != null)
        {
            Dictionary<int, (long Off, int Len, int Raw, uint Crc, byte Flags)> old;
            lock (_lock)
            {
                EnsureTableLocked(rs.Old);
                old = rs.Old.Table!;
            }
            using var fs = old.Count > 0 ? new FileStream(rs.Old.File(DirectoryPath), FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess) : null;
            foreach (var (li, t) in old)
            {
                if (rs.EncodeSet.Contains(li))
                    continue;
                var b = new byte[t.Len];
                fs!.Position = t.Off;
                fs.ReadExactly(b);
                if (Crc32.Compute(b) != t.Crc)
                    continue;   // a corrupt chunk is not carried forward (it was reported on read)
                blobs.Add((li, b, t.Raw, t.Crc, t.Flags));
            }
        }
        foreach (var (li, _, _, S, N) in rs.Encode)
        {
            if (N == 0)
                continue;   // removed
            var raw = EncodeEntry(S, N);
            byte flags = 0;
            byte[] stored = raw;
            if (Compress && raw.Length >= CompressMinBytes)
            {
                var buf = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(raw.Length));
                try
                {
                    if (BrotliEncoder.TryCompress(raw, buf, out int n, quality: 4, window: 22) && n < raw.Length * 0.88)
                    {
                        stored = buf.AsSpan(0, n).ToArray();
                        flags = 1;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buf); }
            }
            blobs.Add((li, stored, raw.Length, Crc32.Compute(stored), flags));
        }
        blobs.Sort((a, b) => a.Li.CompareTo(b.Li));
        var table = new Dictionary<int, (long, int, int, uint, byte)>();
        if (blobs.Count == 0)
            return (table, 0, 0, null);
        using var w = new ChunkWriter(64 * 1024);
        w.U32(RegionMagic);
        w.U16(FormatVersion);
        w.U16((ushort)RegionChunks);
        w.I32(rs.Rx);
        w.I32(rs.Rz);
        w.U32((uint)blobs.Count);
        long off = 20 + blobs.Count * 21L;
        foreach (var b in blobs)
        {
            w.U16((ushort)b.Li);
            w.U32((uint)off);
            w.U32((uint)b.Stored.Length);
            w.U32((uint)b.Raw);
            w.U32(b.Crc);
            w.U8(b.Flags);
            w.U16(0);
            table[b.Li] = (off, b.Stored.Length, b.Raw, b.Crc, b.Flags);
            off += b.Stored.Length;
        }
        foreach (var b in blobs)
            w.Raw(b.Stored);
        string file = Path.Combine(DirectoryPath, $"r.{rs.Rx}.{rs.Rz}.{rs.NewGen}.bin");
        string tmp = file + ".tmp";
        WriteDurable(tmp, w.Written);
        File.Move(tmp, file, overwrite: true);
        return (table, blobs.Count, w.Length, file);
    }

    private static byte[] EncodeEntry(Sect[] s, int n)
    {
        using var w = new ChunkWriter(256);
        w.VarUInt((ulong)n);
        for (int i = 0; i < n; i++)
        {
            w.VarUInt((ulong)s[i].Id);
            w.VarUInt((ulong)s[i].Version);
            w.Bytes(s[i].Data);
        }
        return w.ToArray();
    }

    /// <summary>Test hook: a save that dies after writing its region files and before committing the manifest (the gate's
    /// crash simulation).</summary>
    internal static bool CrashBeforeCommit;

    private static void WriteDurable(string path, ReadOnlySpan<byte> data)
    {
        if (CrashBeforeCommit && path.EndsWith("manifest.tmp", StringComparison.Ordinal))
            throw new IOException("simulated crash before the commit");
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        fs.Write(data);
        fs.Flush(flushToDisk: true);
    }

    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    /// <summary>fsync the directory so the renames are on disk (POSIX); no-op elsewhere.</summary>
    private static void SyncDirectory(string dir)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            int fd = open(dir, 0);
            if (fd >= 0)
            {
                fsync(fd);
                close(fd);
            }
        }
        catch { /* best effort */ }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        Flush();
        _disposed = true;
    }

    // ───────────────────────────── global sections ─────────────────────────────

    /// <summary>World-level sections, saved in the manifest (same API as chunks, no coordinates).</summary>
    public sealed class ChunkGlobal
    {
        private readonly ChunkStore _s;
        internal ChunkGlobal(ChunkStore s)
        {
            _s = s;
        }
        public void Write(string section, ChunkWriteFn write)
        {
            using var w = new ChunkWriter(256);
            write(w);
            Write(section, w.Written);
        }
        public void Write(string section, ReadOnlySpan<byte> bytes)
        {
            var sec = _s.Section(section);
            var data = bytes.ToArray();
            lock (_s._lock)
            {
                SetSect(_s._global, sec.Id, sec.Version, data);
                _s._globalDirty = true;
            }
        }
        public bool TryRead(string section, out ChunkReader reader)
        {
            reader = default;
            lock (_s._lock)
            {
                if (!_s._sections.TryGetValue(section, out var sec))
                    return false;
                var e = _s._global;
                for (int i = 0; i < e.N; i++)
                    if (e.S[i].Id == sec.Id)
                    {
                        var x = e.S[i];
                        if (x.Version < sec.Version)
                            x = _s.UpgradeLocked(i, sec, e, int.MinValue, 0);
                        reader = new ChunkReader(x.Data) { Version = x.Version };
                        return true;
                    }
            }
            return false;
        }
        public void Remove(string section)
        {
            lock (_s._lock)
            {
                if (!_s._sections.TryGetValue(section, out var sec))
                    return;
                var e = _s._global;
                for (int i = 0; i < e.N; i++)
                if (e.S[i].Id == sec.Id)
                {
                    e.S[i] = e.S[e.N - 1];
                    e.S[--e.N] = null!;
                    _s._globalDirty = true;
                    return;
                }
            }
        }
    }
}

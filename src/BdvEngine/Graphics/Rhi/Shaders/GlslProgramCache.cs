using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BdvEngine.Rhi.Shaders;

/// <summary>
/// [webgpu] Translations are pure functions of (vertex source, fragment source, options, translator code): they are
/// cached in memory (process-wide) and on disk (across launches), so the second launch pays ~0.1–0.3 ms per program
/// instead of translate + shaderc (~10–40 ms). docs/WEBGPU.md §3 (cost) and §5 risk 4.
/// <list type="bullet">
/// <item>Key: SHA-256 of both sources (UTF-16) + every <see cref="GlslTranslateOptions"/> field that is not a delegate
///   (enumerated by reflection, so a new option is keyed automatically; <see cref="GlslTranslateOptions.CacheSalt"/>
///   included). The program name is NOT part of the key: entries are translated under a placeholder name and the
///   caller's name is put back on every hit (it only appears in <see cref="TranslatedProgram.Name"/> and a GLSL comment),
///   so a hit is byte-identical to a fresh translation under that name.</item>
/// <item>Disk entries additionally live under the translator fingerprint (<see cref="GlslTranslatorFingerprint"/>, a hash
///   of the translator's IL computed once per process), so an entry is never served to another build of the translator.
///   Options with a <see cref="GlslTranslateOptions.Classify"/> / <see cref="GlslTranslateOptions.TextureKind"/> delegate
///   are only cached in memory (keyed by delegate identity) unless they carry a <see cref="GlslTranslateOptions.CacheSalt"/>.
///   Translations with errors are not written to disk.</item>
/// <item>Thread-safe: concurrent requests for the same key share one translation; different keys translate in parallel
///   (no lock is held while shaderc runs).</item>
/// <item>Location: <c>BDV_SHADER_CACHE=&lt;dir&gt;</c> | <c>off</c>; default <c>~/Library/Caches/BdvEngine/shaders</c> (macOS),
///   <c>$XDG_CACHE_HOME/BdvEngine/shaders</c> (Linux). See <see cref="GlslDiskCache"/>.</item>
/// </list>
/// </summary>
public static class GlslProgramCache
{
    /// <summary>The name translations are produced under; replaced by the caller's name on every hit.</summary>
    internal const string NamePlaceholder = "{{bdv-glsl-program-name-5c1e}}";

    private sealed class Entry
    {
        public required TranslatedProgram Canonical;   // Name = placeholder
        public bool NameInText;                         // the placeholder occurs in the GLSL / issues
    }

    private readonly record struct Key(ulong A, ulong B, ulong C, ulong D);

    private static readonly ConcurrentDictionary<Key, Lazy<Entry>> _mem = new();

    // ── counters ──
    private static long _shippedHits;   // [malleus-perf2]
    /// <summary>[malleus-perf2] Programs read from the app's shipped translations (first launch).</summary>
    public static long ShippedHits => Interlocked.Read(ref _shippedHits);
    private static long _memHits, _diskHits, _misses, _uncached, _writes, _corrupt, _diskErrors, _bytesRead, _bytesWritten;
    private static long _translateTicks, _loadTicks, _writeTicks, _keyTicks;

    /// <summary>Translate (or fetch) a program. Same contract as <see cref="GlslTranslator.Translate"/>; the result may share
    /// its <see cref="TranslatedProgram.Layout"/> and SPIR-V arrays with other callers: treat them as read-only.</summary>
    public static TranslatedProgram Translate(string name, string vs, string fs, GlslTranslateOptions? o)
    {
        o ??= GlslTranslateOptions.Default;
        if (name.AsSpan().IndexOfAny('\n', '\r') >= 0)
        {
            // a line break in the name would change the GLSL (the name is in a // comment): not cacheable by source
            Interlocked.Increment(ref _uncached);
            return Timed(() => GlslTranslator.Translate(name, vs, fs, o), ref _translateTicks);
        }
        long t0 = Stopwatch.GetTimestamp();
        var (key, diskable) = MakeKey(vs, fs, o);
        Interlocked.Add(ref _keyTicks, Stopwatch.GetTimestamp() - t0);

        if (_memoryClosed && !_mem.ContainsKey(key))
        {   // [malleus-memdiet] after ClearMemory(close): served from the disk cache, kept by its program only (not again in memory)
            return Materialize(Produce(key, vs, fs, o, diskable), name);
        }
        var mine = new Lazy<Entry>(() => Produce(key, vs, fs, o, diskable), LazyThreadSafetyMode.ExecutionAndPublication);
        var lazy = _mem.GetOrAdd(key, mine);
        Entry e;
        try
        {
            e = lazy.Value;
        }
        catch
        {
            _mem.TryRemove(new KeyValuePair<Key, Lazy<Entry>>(key, lazy));
            throw;
        }
        if (!ReferenceEquals(lazy, mine))
            Interlocked.Increment(ref _memHits);
        return Materialize(e, name);
    }

    /// <summary>Optional: start the once-per-process setup (cache location, translator fingerprint, ~10–25 ms) on the thread
    /// pool, e.g. while the device is being created, so the first <see cref="Translate"/> doesn't pay it.</summary>
    public static void Prewarm()
    {
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                if (GlslDiskCache.Root != null)
                {
                    _ = GlslTranslatorFingerprint.Value;
                    _fingerprintTouched = true;
                }
            }
            catch { }
        }, null);
    }

    /// <summary>[malleus-perf2] Translations shipped with the app, read when the user cache misses (GlslDiskCache.ShippedRoot):
    /// a directory holding <c>&lt;fingerprint&gt;/&lt;key&gt;.bin</c> files copied from a user cache (tools/perf/ship_caches.sh).</summary>
    public static string? ShippedRoot
    {
        get => GlslDiskCache.ShippedRoot; set => GlslDiskCache.ShippedRoot = value;
    }
    /// <summary>[malleus-perf2] The user cache's directory for the current translator (what to ship).</summary>
    public static string? UserDirectory => GlslDiskCache.Dir;

    /// <summary>Drop the in-memory cache (the disk cache stays). [malleus-memdiet] <paramref name="close"/>: and keep later
    /// translations out of it (an app's loading is over: a program made afterwards — first needed in play, or re-created by the
    /// pipeline precache's thread — is read from the disk cache, ~0.2 ms, instead of staying in memory for good; MALLEUS: 42 MB
    /// of GLSL, SPIR-V and layouts a minute after loading). <see cref="OpenMemory"/> undoes it.</summary>
    public static void ClearMemory(bool close = false)
    {
        _memoryClosed = close;
        _mem.Clear();
    }
    /// <summary>[malleus-memdiet] Cache translations in memory again (after <c>ClearMemory(close: true)</c>).</summary>
    public static void OpenMemory() => _memoryClosed = false;
    private static volatile bool _memoryClosed;

    /// <summary>Use <paramref name="dir"/> as the disk cache root (null = disable) instead of <c>BDV_SHADER_CACHE</c> / the
    /// default; <see cref="ResetDisk"/> goes back to the environment.</summary>
    public static void ConfigureDisk(string? dir) => GlslDiskCache.Configure(dir);
    public static void ResetDisk() => GlslDiskCache.Configure(null, reset: true);

    /// <summary>The disk cache root, or null when disabled (<see cref="DiskDisabledReason"/> says why).</summary>
    public static string? DiskRoot => GlslDiskCache.Root;
    public static string? DiskDisabledReason => GlslDiskCache.DisabledReason;
    /// <summary>Where entries of this translator build live (computes the fingerprint), or null when disabled.</summary>
    public static string? DiskDirectory => GlslDiskCache.Dir;
    /// <summary>The translator fingerprint (computed on first use; ~10–30 ms once per process).</summary>
    public static GlslTranslatorFingerprint.Result Fingerprint => GlslTranslatorFingerprint.Value;

    public readonly record struct CacheStats(
        long MemoryHits, long DiskHits, long Misses, long Uncached, long DiskWrites, long Corrupt, long DiskErrors,
        double TranslateMs, double LoadMs, double WriteMs, double KeyMs, double FingerprintMs, long BytesRead, long BytesWritten)
    {
        public long Requests => MemoryHits + DiskHits + Misses + Uncached;
    }

    public static CacheStats Stats => new(
        Interlocked.Read(ref _memHits), Interlocked.Read(ref _diskHits), Interlocked.Read(ref _misses), Interlocked.Read(ref _uncached),
        Interlocked.Read(ref _writes), Interlocked.Read(ref _corrupt), Interlocked.Read(ref _diskErrors),
        Ms(ref _translateTicks), Ms(ref _loadTicks), Ms(ref _writeTicks), Ms(ref _keyTicks),
        _fingerprintTouched ? GlslTranslatorFingerprint.Value.Ms : 0, Interlocked.Read(ref _bytesRead), Interlocked.Read(ref _bytesWritten));

    public static void ResetStats()
    {
        _memHits = _diskHits = _misses = _uncached = _writes = _corrupt = _diskErrors = _bytesRead = _bytesWritten = 0;
        _translateTicks = _loadTicks = _writeTicks = _keyTicks = 0;
        Interlocked.MemoryBarrier();
    }

    /// <summary>One line for logs: <c>[shadercache] 195 programs: 190 disk hits (31.2 ms, 0.16/program), 5 misses (152 ms
    /// translating, 30.4/program), 0 memory hits, fingerprint 14 ms, dir ~/Library/Caches/BdvEngine/shaders/0123456789abcdef</c>.</summary>
    public static string Summary()
    {
        var s = Stats;
        string dir = GlslDiskCache.Root == null ? "disk off (" + GlslDiskCache.DisabledReason + ")" : "dir " + Tilde(_fingerprintTouched ? GlslDiskCache.Dir! : GlslDiskCache.Root!);
        string Per(double ms, long n) => n > 0 ? (ms / n).ToString("F2", CultureInfo.InvariantCulture) : "-";
        string corrupt = (s.Corrupt > 0 ? $", {s.Corrupt} corrupt entries replaced" : "") + (s.DiskErrors > 0 ? $", {s.DiskErrors} disk errors" : "");
        return string.Create(CultureInfo.InvariantCulture,
            $"[shadercache] {s.Requests} programs: {s.DiskHits} disk hits ({s.LoadMs:F1} ms, {Per(s.LoadMs, s.DiskHits)}/program), " +
            $"{s.Misses + s.Uncached} misses ({s.TranslateMs:F0} ms translating, {Per(s.TranslateMs, s.Misses + s.Uncached)}/program; {s.DiskWrites} written, {s.WriteMs:F1} ms), " +
            $"{s.MemoryHits} memory hits, keys {s.KeyMs:F1} ms, fingerprint {s.FingerprintMs:F1} ms{corrupt}, {dir}");
    }

    // ── internals ──

    private static volatile bool _fingerprintTouched;

    private static Entry Produce(Key key, string vs, string fs, GlslTranslateOptions o, bool diskable)
    {
        // The disk cache must never make a translation fail: any unexpected error there (fingerprint, I/O, format) is a
        // miss, counted in DiskErrors, and the program is translated as if there were no cache.
        string? dir = null;
        byte[]? kb = null;
        string? hex = null;
        if (diskable)
        {
            long t0 = Stopwatch.GetTimestamp();
            try
            {
                if (GlslDiskCache.Root != null)
                {
                    dir = GlslDiskCache.Dir;           // computes the fingerprint on first use
                    _fingerprintTouched = true;
                    kb = KeyBytes(key);
                    hex = Convert.ToHexStringLower(kb);
                    var hit = GlslDiskCache.TryLoad(dir!, kb, hex, out int bytes, out bool corrupt);
                    if (corrupt)
                        Interlocked.Increment(ref _corrupt);
                    if (hit != null)
                    {
                        Interlocked.Increment(ref _diskHits);
                        Interlocked.Add(ref _bytesRead, bytes);
                        return Wrap(hit);
                    }
                    // [malleus-perf2] the translations shipped with the app (a first launch: the user cache is empty) — copied into
                    // the user cache on a hit
                    if (GlslDiskCache.ShippedDir is { } sd && GlslDiskCache.TryLoadShipped(sd, kb, hex, out int sb) is { } shipped)
                    {
                        Interlocked.Increment(ref _diskHits);
                        Interlocked.Increment(ref _shippedHits);
                        Interlocked.Add(ref _bytesRead, sb);
                        try
                        {
                            GlslDiskCache.Store(dir!, kb, hex, shipped);
                        }
                        catch { }
                        return Wrap(shipped);
                    }
                }
            }
            catch (Exception) { dir = null; Interlocked.Increment(ref _diskErrors); }
            finally { Interlocked.Add(ref _loadTicks, Stopwatch.GetTimestamp() - t0); }
        }
        Interlocked.Increment(ref _misses);
        var p = Timed(() => GlslTranslator.Translate(NamePlaceholder, vs, fs, o), ref _translateTicks);
        if (dir != null && p.Ok)
        {
            long t0 = Stopwatch.GetTimestamp();
            int n = 0;
            try
            {
                n = GlslDiskCache.Store(dir, kb!, hex!, p);
            }
            catch (Exception) { Interlocked.Increment(ref _diskErrors); }
            Interlocked.Add(ref _writeTicks, Stopwatch.GetTimestamp() - t0);
            if (n > 0)
            {
                Interlocked.Increment(ref _writes);
                Interlocked.Add(ref _bytesWritten, n);
            }
        }
        return Wrap(p);
    }

    private static Entry Wrap(TranslatedProgram p)
    {
        bool inText = p.VulkanVertex.Contains(NamePlaceholder, StringComparison.Ordinal) || p.VulkanFragment.Contains(NamePlaceholder, StringComparison.Ordinal)
                   || p.GlVertex.Contains(NamePlaceholder, StringComparison.Ordinal) || p.GlFragment.Contains(NamePlaceholder, StringComparison.Ordinal)
                   || p.Issues.Any(i => i.Message.Contains(NamePlaceholder, StringComparison.Ordinal) || i.Code.Contains(NamePlaceholder, StringComparison.Ordinal));
        return new Entry { Canonical = p, NameInText = inText };
    }

    /// <summary>A per-caller copy: the caller's name in Name and the GLSL; layout and SPIR-V shared.</summary>
    private static TranslatedProgram Materialize(Entry e, string name)
    {
        var c = e.Canonical;
        string R(string s) => e.NameInText ? s.Replace(NamePlaceholder, name, StringComparison.Ordinal) : s;
        var p = new TranslatedProgram
        {
            Name = name,
            VulkanVertex = R(c.VulkanVertex),
            VulkanFragment = R(c.VulkanFragment),
            GlVertex = R(c.GlVertex),
            GlFragment = R(c.GlFragment),
            SpirvVertex = c.SpirvVertex,
            SpirvFragment = c.SpirvFragment,
            Layout = c.Layout,
        };
        foreach (var i in c.Issues)
            p.Issues.Add(e.NameInText ? i with
            {
                Code = R(i.Code),
                Message = R(i.Message)
            } : i);
        return p;
    }

    // ── key ──

    private static FieldInfo[]? _optionFields;
    private static readonly ConditionalWeakTable<Delegate, string> _delegateIds = new();
    private static long _nextDelegateId;

    /// <summary>SHA-256 over the options and both sources. <c>diskable</c> = the key fully describes the translation
    /// (no delegate, or a salt standing for them).</summary>
    private static (Key Key, bool Diskable) MakeKey(string vs, string fs, GlslTranslateOptions o)
    {
        var fields = _optionFields ??= typeof(GlslTranslateOptions).GetFields(BindingFlags.Public | BindingFlags.Instance)
            .OrderBy(f => f.Name, StringComparer.Ordinal).ToArray();
        var sb = new StringBuilder("bdv-glsl-key/1");
        bool salted = o.CacheSalt != null, hasDelegate = false;
        foreach (var f in fields)
        {
            var v = f.GetValue(o);
            sb.Append('|').Append(f.Name).Append('=');
            if (v is Delegate d)
            {
                hasDelegate = true;
                if (!salted)
                    sb.Append(_delegateIds.GetValue(d, _ => "#" + Interlocked.Increment(ref _nextDelegateId)));
                else
                    sb.Append("salted");
            }
            else if (v is string s)
                sb.Append(s.Length).Append(':').Append(s);
            else
                sb.Append(Convert.ToString(v, CultureInfo.InvariantCulture) ?? "null");
        }
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(h, sb.ToString());
        Append(h, vs);
        Append(h, fs);
        Span<byte> k = stackalloc byte[32];
        h.GetHashAndReset(k);
        var key = new Key(BinaryPrimitives.ReadUInt64LittleEndian(k), BinaryPrimitives.ReadUInt64LittleEndian(k[8..]),
                          BinaryPrimitives.ReadUInt64LittleEndian(k[16..]), BinaryPrimitives.ReadUInt64LittleEndian(k[24..]));
        return (key, !hasDelegate || salted);
    }

    private static void Append(IncrementalHash h, string s)
    {
        Span<byte> n = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(n, s.Length);
        h.AppendData(n);
        h.AppendData(MemoryMarshal.AsBytes(s.AsSpan()));
    }

    private static byte[] KeyBytes(Key k)
    {
        var b = new byte[32];
        BinaryPrimitives.WriteUInt64LittleEndian(b, k.A);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), k.B);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16), k.C);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(24), k.D);
        return b;
    }

    private static T Timed<T>(Func<T> f, ref long ticks)
    {
        long t0 = Stopwatch.GetTimestamp();
        try
        {
            return f();
        }
        finally { Interlocked.Add(ref ticks, Stopwatch.GetTimestamp() - t0); }
    }

    private static double Ms(ref long ticks) => Interlocked.Read(ref ticks) * 1000.0 / Stopwatch.Frequency;

    private static string Tilde(string p)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return home.Length > 0 && p.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? "~" + p[home.Length..] : p;
    }
}

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BdvEngine.Rhi.Shaders;

/// <summary>
/// [malleus-perf] Pipeline precache (docs/native/perf.md, "Loading under load"). Creating a render pipeline on Metal compiles
/// its shaders in the system compiler service: 0.2–1 s for MALLEUS's ~150–220 pipelines with a warm system cache, 27–98 s cold
/// on a busy machine — and wgpu creates pipelines under a device-wide lock, so creating them in parallel does not help. What
/// helps is creating them EARLIER: every pipeline a run creates is recorded (the program's GLSL once, then its pipeline states)
/// under <c>~/Library/Caches/BdvEngine/pipelines/&lt;app&gt;/</c>; at the next start a background thread re-creates those
/// programs and pipelines while the app does its other loading (MALLEUS: world generation), and the first
/// <see cref="Shader"/> that needs a program takes the precached one, pipelines included. A precache entry that no longer
/// matches (a shader changed) is simply never taken. WebGPU only; <c>BDV_PIPELINE_PRECACHE=0</c> turns it off.
/// <para>[malleus-memdiet] Per install: the manifest is shared by every build of the app on the machine (several workspaces of
/// a project, or a player's previous version for three days after an update), but a run precreates only the programs ITS
/// install used in its recent runs (<see cref="InstallId"/>; <c>installs/&lt;id&gt;.txt</c> next to the manifest), or — on an
/// install's first run — the shipped set's. A precreated pipeline costs ~2–3 MB of process memory (wgpu's shader IR, the Metal
/// library and pipeline state): re-creating every build's programs cost MALLEUS runs on a shared machine up to ~4 GB.</para>
/// </summary>
public static class PipelinePrecache
{
    public static readonly bool Enabled = Environment.GetEnvironmentVariable("BDV_PIPELINE_PRECACHE") != "0";
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private static string? _dir;
    private static readonly HashSet<string> _known = new();          // manifest lines already on disk (program key + state)
    private static readonly HashSet<string> _programsWritten = new();
    private static readonly ConcurrentDictionary<string, GpuGlslProgram> _ready = new();
    private static Thread? _thread;
    private static volatile bool _stop;
    /// <summary>Programs / pipelines the background thread created, and programs taken by the app.</summary>
    public static int PrecachedPrograms, PrecachedPipelines, Taken;
    /// <summary>[malleus-memdiet] Precreated programs no shader has taken (yet).</summary>
    public static int Unclaimed => _ready.Count;
    /// <summary>[malleus-memdiet] Programs in the shared manifest this run left out: other installs' (or not used by this
    /// install in its last <see cref="KeepRuns"/> runs).</summary>
    public static int SkippedOtherInstalls;
    /// <summary>[malleus-memdiet] Which install this is — the programs it used are remembered per install. Default: the folder of
    /// the executable (<see cref="AppContext.BaseDirectory"/>); an app whose builds run from changing folders sets something
    /// stable (MALLEUS: its project folder). <c>BDV_PIPELINE_INSTALL</c> overrides.</summary>
    public static string? InstallId = Environment.GetEnvironmentVariable("BDV_PIPELINE_INSTALL") is { Length: > 0 } pi ? pi : null;
    /// <summary>[malleus-memdiet] A program this install has not used in this many of its runs is no longer precreated by it.</summary>
    public static int KeepRuns = 40;
    /// <summary>[malleus-memdiet] Precreate only this install's programs (default on; <c>BDV_PIPELINE_PER_INSTALL=0</c>: the
    /// whole shared manifest, as before — A/B).</summary>
    public static bool PerInstall = Environment.GetEnvironmentVariable("BDV_PIPELINE_PER_INSTALL") != "0";
    public static double PrecacheMs;

    // next to the GLSL translation cache (…/BdvEngine/shaders/<fingerprint>) — …/BdvEngine/pipelines/<app>
    // [malleus-perf2] one level up from the shader root, as documented (it was two: ~/Library/Caches/pipelines, shared by every
    // BDV_SHADER_CACHE root — a "cold" run with its own shader root still found another root's precache)
    private static string Dir => _dir ??= Path.Combine(
        GlslDiskCache.Root is { } r ? Path.GetFullPath(Path.Combine(r, "..", "pipelines")) : Path.Combine(Path.GetTempPath(), "bdv-pipelines"),
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Name ?? "app");
    private static string Manifest => Path.Combine(Dir, "manifest.jsonl");

    internal static string KeyOf(string name, string vs, string fs)
    {
        Span<byte> h = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(name + "\u0001" + vs + "\u0001" + fs), h);
        return Convert.ToHexString(h[..12]);
    }

    /// <summary>The precached program for these sources, if the background thread made one (it is handed over: taken once).</summary>
    internal static GpuGlslProgram? Take(string name, string vs, string fs)
    {
        if (_ready.IsEmpty)
            return null;
        string key = KeyOf(name, vs, fs);
        lock (_used)
            _used.Add(key);
        if (Interlocked.Exchange(ref _pruneHooked, 1) == 0)
            BdvEngine.Dev.LiveHosting.AtExit(Prune);   // [malleus-glue] not ProcessExit: it kept every hosted run loaded (#51)
        if (!_ready.TryRemove(key, out var p))
            return null;
        Interlocked.Increment(ref Taken);
        p.SourceVs = null;
        p.SourceFs = null;   // [malleus-perf2] (made from its file: the key recorded on it is enough)
        return p;
    }

    // ── [wyrdmark-perf-render] programs prepared for a switch (a surface hook's specialised variant: SurfaceHookPrograms.PrepareSwitch) ──
    private static readonly ConcurrentDictionary<string, Task> _preparing = new();
    private static readonly ConcurrentDictionary<string, byte> _prepareFailed = new();
    /// <summary>[wyrdmark-perf-render] Programs made by <see cref="Prepare"/> (stats / gates).</summary>
    public static int Prepared;

    /// <summary>[wyrdmark-perf-render] Make the program for (<paramref name="name"/>, <paramref name="vs"/>, <paramref name="fs"/>)
    /// and a pipeline for each of <paramref name="states"/> on a worker thread, parked for <see cref="Take"/> — the
    /// <see cref="Shader"/> with these sources then takes it at its first use and compiles nothing on the main thread. True
    /// once it is parked; false while it is being made (or when making it failed: the caller keeps what it draws with). Main
    /// thread; costs a dictionary lookup per call once started.</summary>
    internal static bool Prepare(GpuDevice d, string name, string vs, string fs, IReadOnlyList<GpuGlslProgram.PipelineState> states)
    {
        string key = KeyOf(name, vs, fs);
        if (_ready.ContainsKey(key))
            return true;
        if (_prepareFailed.ContainsKey(key))
            return false;
        if (_preparing.TryGetValue(key, out var t))
        {
            if (!t.IsCompleted)
                return false;
            _preparing.TryRemove(key, out _);
            if (t.IsFaulted)
            {
                _prepareFailed[key] = 1;
                Console.WriteLine($"[pipelines] preparing '{name}' failed: {t.Exception?.InnerException?.Message}");
                return false;
            }
            return _ready.ContainsKey(key);
        }
        var st = states.ToArray();
        _preparing[key] = ThreadQos.Run(() =>
        {
            var p = GpuGlslProgram.Create(d, name, vs, fs);
            p.PrecacheKey = key;
            foreach (var s in st)
                p.Pipeline(s, record: false);
            Interlocked.Increment(ref Prepared);
            _ready[key] = p;   // handed over only once all its pipelines exist
        }, QosClass.UserInitiated);
        return false;
    }

    // programs this run used (taken or recorded) get their file touched at exit; programs no run used for 3 days (shaders that
    // changed since, other builds) are dropped from the manifest, so they stop being precreated
    private static readonly HashSet<string> _used = new();
    private static int _pruneHooked;
    private static void Prune()
    {
        try
        {
            HashSet<string> used;
            lock (_used)
                used = new(_used);
            SaveInstall(used);   // [malleus-memdiet]
            var now = DateTime.UtcNow;
            foreach (var k in used)
            {
                var f = Path.Combine(Dir, k + ".json");
                if (File.Exists(f))
                    File.SetLastWriteTimeUtc(f, now);
            }
            var stale = new HashSet<string>();
            foreach (var f in Directory.GetFiles(Dir, "*.json"))
                if (now - File.GetLastWriteTimeUtc(f) > TimeSpan.FromDays(3))
                {
                    stale.Add(Path.GetFileNameWithoutExtension(f));
                    File.Delete(f);
                }
            if (stale.Count == 0)
                return;
            string[] lines;
            lock (_known)
                lines = _known.ToArray();
            File.WriteAllLines(Manifest, lines.Where(l => l.Length > 8 && !stale.Contains(l.Substring(6, Math.Max(0, l.IndexOf('"', 6) - 6)))));
        }
        catch { }
    }

    /// <summary>Record a pipeline the app created (main thread, at creation: rare).</summary>
    internal static void Record(GpuGlslProgram p, in GpuGlslProgram.PipelineState s)
    {
        if (!Enabled || (p.PrecacheKey == null && (p.SourceVs == null || p.SourceFs == null)) || p.Device.Backend != GraphicsBackend.WebGpu || GlslDiskCache.Root == null)
            return;
        try
        {
            string key = p.PrecacheKey ??= KeyOf(p.Name, p.SourceVs!, p.SourceFs!);
            lock (_used)
                _used.Add(key);
            if (Interlocked.Exchange(ref _pruneHooked, 1) == 0)
                BdvEngine.Dev.LiveHosting.AtExit(Prune);   // [malleus-glue] (#51)
            string line = "{\"p\":\"" + key + "\",\"s\":" + JsonSerializer.Serialize(s, Json) + "}";
            lock (_known)
            {
                // [malleus-perf2] the sources are kept only to write the program's file: once it exists the key is all a later
                // pipeline state needs (MALLEUS: ~20 MB of GLSL held by live programs)
                if (p.SourceVs != null && File.Exists(Path.Combine(Dir, key + ".json")))
                {
                    p.SourceVs = null;
                    p.SourceFs = null;
                }
                if (_known.Count > 20000 || !_known.Add(line))
                    return;
                Directory.CreateDirectory(Dir);
                if (_programsWritten.Add(key))
                {
                    string pf = Path.Combine(Dir, key + ".json");
                    if (!File.Exists(pf) && p.SourceVs != null && p.SourceFs != null)
                        File.WriteAllText(pf, JsonSerializer.Serialize(new Prog { Name = p.Name, Vs = p.SourceVs, Fs = p.SourceFs }, Json));
                }
                if (p.SourceVs != null && File.Exists(Path.Combine(Dir, key + ".json")))
                {
                    p.SourceVs = null;
                    p.SourceFs = null;
                }   // [malleus-perf2]
                File.AppendAllText(Manifest, line + "\n");
            }
        }
        catch { /* a cache: never fail a draw */ }
    }

    private sealed class Prog
    {
        public string Name = "", Vs = "", Fs = "";
    }

    // ── [malleus-memdiet] per-install lists: "run N" then "key lastRun" lines ──
    private static string LineKey(string l) => l.Length > 8 ? l.Substring(6, Math.Max(0, l.IndexOf('"', 6) - 6)) : "";
    private static string InstallFile => Path.Combine(Dir, "installs",
        KeyOf("install", Path.GetFullPath(InstallId ?? AppContext.BaseDirectory).TrimEnd('/', '\\'), "") + ".txt");
    private static int _installRun;
    private static readonly Dictionary<string, int> _installLast = new();

    /// <summary>The program keys this install precreates: those its last <see cref="KeepRuns"/> runs used; with no list yet, the
    /// shipped set's programs (null = no restriction: no list and no shipped set — the shared manifest, as before).</summary>
    private static HashSet<string>? InstallKeys()
    {
        try
        {
            if (File.Exists(InstallFile))
            {
                var lines = File.ReadAllLines(InstallFile);
                lock (_installLast)
                {
                    foreach (var l in lines)
                    {
                        var sp = l.Split(' ');
                        if (sp.Length != 2 || !int.TryParse(sp[1], out var n))
                            continue;
                        if (sp[0] == "run")
                            _installRun = n;
                        else
                            _installLast[sp[0]] = n;
                    }
                    var keep = new HashSet<string>();
                    foreach (var (k, n) in _installLast)
                    if (_installRun - n < KeepRuns)
                        keep.Add(k);
                    if (keep.Count > 0)
                        return keep;
                }
            }
            if (ShippedDir != null && File.Exists(Path.Combine(ShippedDir, "manifest.jsonl")))
            {
                var keep = new HashSet<string>();
                foreach (var l in File.ReadAllLines(Path.Combine(ShippedDir, "manifest.jsonl")))
                    keep.Add(LineKey(l));
                return keep;
            }
        }
        catch { }
        return null;
    }

    /// <summary>At exit: this run's programs get this run's number; programs this install has not used in <see cref="KeepRuns"/>
    /// runs are dropped from its list (written atomically: two runs of one install may end together).</summary>
    private static void SaveInstall(HashSet<string> used)
    {
        try
        {
            lock (_installLast)
            {
                if (_installLast.Count == 0 && File.Exists(InstallFile))
                {
                    _ = InstallKeys();
                }
                int run = _installRun + 1;
                foreach (var k in used)
                    _installLast[k] = run;
                var sb = new StringBuilder().Append("run ").Append(run).Append('\n');
                foreach (var (k, n) in _installLast)
                if (run - n < KeepRuns)
                    sb.Append(k).Append(' ').Append(n).Append('\n');
                Directory.CreateDirectory(Path.GetDirectoryName(InstallFile)!);
                string tmp = InstallFile + "." + Environment.ProcessId + ".tmp";
                File.WriteAllText(tmp, sb.ToString());
                File.Move(tmp, InstallFile, overwrite: true);
            }
        }
        catch { }
    }

    /// <summary>[malleus-perf2] A pipeline set shipped with the app (read only; the same manifest + program files as the user
    /// cache, e.g. MALLEUS's <c>assets/pipelines</c>): on a first launch — no user manifest yet — the background thread starts
    /// from it, so even the first run creates its pipelines on that thread while the world is generated, not one by one on the
    /// main thread at first draw. Set by the app, or <c>BDV_PIPELINE_SHIPPED</c>; [underhock] otherwise <c>gpu/pipelines</c> beside
    /// the program, if it is there (<c>tools/ship_gpu_set.sh</c> makes it for a published game).</summary>
    public static string? ShippedDir = Environment.GetEnvironmentVariable("BDV_PIPELINE_SHIPPED") is { Length: > 0 } sp ? sp : GlslDiskCache.BesideProgram("pipelines");
    /// <summary>[malleus-perf2] True when this run's precache came from <see cref="ShippedDir"/>.</summary>
    public static bool FromShipped
    {
        get; private set;
    }
    private static string ProgramFile(string key)
    {
        var f = Path.Combine(Dir, key + ".json");
        if (File.Exists(f) || ShippedDir == null)
            return f;
        var s = Path.Combine(ShippedDir, key + ".json");
        return File.Exists(s) ? s : f;
    }

    /// <summary>Start re-creating the recorded programs and pipelines on a background thread (call once the device exists).</summary>
    public static void Start(GpuDevice d)
    {
        if (!Enabled || _thread != null || d.Backend != GraphicsBackend.WebGpu || GlslDiskCache.Root == null)
            return;
        string[] lines;
        try
        {
            lines = File.Exists(Manifest) ? File.ReadAllLines(Manifest) : Array.Empty<string>();
        }
        catch { return; }
        lock (_known)
        foreach (var l in lines)
            _known.Add(l);
        if (lines.Length == 0 && ShippedDir != null && File.Exists(Path.Combine(ShippedDir, "manifest.jsonl")))
        {
            // the shipped set: precreated now, recorded into the user cache as this run uses it (Record writes the lines)
            try
            {
                lines = File.ReadAllLines(Path.Combine(ShippedDir, "manifest.jsonl"));
                FromShipped = lines.Length > 0;
            }
            catch { lines = Array.Empty<string>(); }
        }
        // [malleus-memdiet] only this install's programs (its recent runs' list; a first run: the shipped set's)
        var mine = PerInstall ? InstallKeys() : null;
        if (mine != null && lines.Length > 0)
        {
            int before = lines.Length;
            var progs = new HashSet<string>();
            foreach (var l in lines)
                progs.Add(LineKey(l));
            lines = lines.Where(l => mine.Contains(LineKey(l))).ToArray();
            var kept = new HashSet<string>();
            foreach (var l in lines)
                kept.Add(LineKey(l));
            SkippedOtherInstalls = progs.Count - kept.Count;
        }
        if (lines.Length == 0)
            return;
        _thread = new Thread(() => Run(d, lines)) { IsBackground = true, Name = "bdv-pipeline-precache" };
        _thread.Start();
    }

    /// <summary>Stop the background thread (device teardown). Returns once the thread has ended: [malleus-glue] it used to give
    /// up after 30 s, and the teardown then released the device under a pipeline still being created (a cold Metal compile on a
    /// busy machine takes longer) — the thread's error-scope pop then hit a released device and wgpu aborted the process (a live
    /// host's hot reload of MALLEUS, REQUESTS #50). The thread checks <c>_stop</c> before every pipeline, so the wait is at most
    /// the one in creation.</summary>
    public static void Stop()
    {
        _stop = true;
        var t = _thread;
        if (t == null)
            return;
        if (t.Join(30000))
            return;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        Console.WriteLine("[webgpu] pipeline precache: waiting for the pipeline in creation before the device goes (a cold compile on a busy machine)");
        t.Join();
        Console.WriteLine($"[webgpu] pipeline precache: stopped after {30 + System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalSeconds:0} s");
    }

    /// <summary>[malleus-memdiet] Stop precreating and dispose every precreated program no shader has taken (each holds its
    /// pipelines: ~1 MB of wgpu shader IR, Metal libraries and pipeline state a pipeline). For an app whose loading is over: a
    /// program first needed later is then created when it is needed (a warm Metal cache makes that a few ms), as without the
    /// precache. Returns the programs released. Main thread (the app's), after the precache thread has handed its programs over.</summary>
    public static int ReleaseUnclaimed()
    {
        Stop();
        int n = 0;
        foreach (var key in _ready.Keys.ToArray())
            if (_ready.TryRemove(key, out var p))
            {
                p.Dispose();
                n++;
            }
        Interlocked.Add(ref ReleasedUnclaimed, n);
        return n;
    }
    /// <summary>[malleus-memdiet] Programs <see cref="ReleaseUnclaimed"/> disposed.</summary>
    public static int ReleasedUnclaimed;

    /// <summary>[malleus-glue] The background thread is running (gates).</summary>
    public static bool Running => _thread is { IsAlive: true };

    private static void Run(GpuDevice d, string[] lines)
    {
        // user-interactive: Metal compiles in its compiler service at the requester's class, and this is the loading's critical
        // path (measured at load 70: 170 pipelines took 94 s at user-initiated, against 4 s on the user-interactive main thread)
        ThreadQos.Set(QosClass.UserInteractive);
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        if (FromShipped && ShippedDir != null)
        {
            // [malleus-perf2] seed the user cache with the shipped set (manifest + program files): from now on it is this app's own
            try
            {
                Directory.CreateDirectory(Dir);
                foreach (var f in Directory.GetFiles(ShippedDir, "*.json"))
                {
                    var dst = Path.Combine(Dir, Path.GetFileName(f));
                    if (!File.Exists(dst))
                        File.Copy(f, dst);
                }
                lock (_known)
                {
                    var add = lines.Where(l => _known.Add(l)).ToArray();
                    File.AppendAllLines(Manifest, add);
                }
            }
            catch { }
        }
        var byProg = new Dictionary<string, List<GpuGlslProgram.PipelineState>>();
        var order = new List<string>();
        foreach (var l in lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(l);
                string key = doc.RootElement.GetProperty("p").GetString()!;
                var st = doc.RootElement.GetProperty("s").Deserialize<GpuGlslProgram.PipelineState>(Json);
                if (!byProg.TryGetValue(key, out var list))
                {
                    byProg[key] = list = new();
                    order.Add(key);
                }
                list.Add(st);
            }
            catch { }
        }
        foreach (var key in order)
        {
            if (_stop)
                return;
            try
            {
                string pf = ProgramFile(key);   // [malleus-perf2] (or the shipped one)
                if (!File.Exists(pf))
                    continue;
                var pr = JsonSerializer.Deserialize<Prog>(File.ReadAllText(pf), Json);
                if (pr == null || KeyOf(pr.Name, pr.Vs, pr.Fs) != key)
                    continue;
                var p = GpuGlslProgram.Create(d, pr.Name, pr.Vs, pr.Fs);
                p.PrecacheKey = key;
                // [malleus-perf3] made from its file: the key is all Record needs (Take drops the sources at hand-over, as
                // before) — a program waiting here unclaimed held ~130 KB of GLSL nothing reads (MALLEUS on a machine shared
                // by several workspaces: ~790 such programs in a village run, ~100 MB of managed heap)
                p.SourceVs = null;
                p.SourceFs = null;
                foreach (var st in byProg[key])
                {
                    if (_stop)
                        return;
                    p.Pipeline(st, record: false);
                    Interlocked.Increment(ref PrecachedPipelines);
                }
                Interlocked.Increment(ref PrecachedPrograms);
                _ready[key] = p;   // handed over only once all its pipelines exist (the main thread never shares it with us)
            }
            catch { /* a stale or broken entry: skipped */ }
        }
        PrecacheMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    public static string Summary() => $"precache: {PrecachedPrograms} programs / {PrecachedPipelines} pipelines in {PrecacheMs:F0} ms, {Taken} taken{(SkippedOtherInstalls > 0 ? $", {SkippedOtherInstalls} other installs' left out" : "")}{(ReleasedUnclaimed > 0 ? $", {ReleasedUnclaimed} unclaimed released" : "")}";
}

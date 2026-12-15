using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace BdvEngine.Editor;

/// <summary>One frame of a creation site: the method and, when the PDB has it, file:line.</summary>
public readonly record struct SiteFrame(string Method, string? File, int Line, int Column)
{
    /// <summary><c>Characters/VillagerView.cs:284</c> relative to <paramref name="root"/> (or the bare file name).</summary>
    public string Where(string? root = null) => File == null ? "(no source)" : $"{CreationSites.Relative(File, root)}:{Line}";
}

/// <summary>Where a group of nodes was created: the first frames outside the engine that map to project
/// source, innermost first (<c>CharacterModels.CreateVillager ← GameViews.SyncChar ← …</c>).</summary>
public sealed class CreationSite
{
    public SiteFrame[] Frames
    {
        get;
    }
    /// <summary>How many nodes were created at exactly this call stack.</summary>
    public int Count;
    internal CreationSite(SiteFrame[] frames) => Frames = frames;

    public SiteFrame? Top => Frames.Length > 0 ? Frames[0] : null;

    /// <summary>"Characters/VillagerView.cs:284 (in CharacterModels.CreateVillager ← GameViews.SyncChar ← …)"</summary>
    public string Describe(string? root = null, int chain = 3)
    {
        if (Frames.Length == 0)
            return "(engine)";
        var f = Frames[0];
        var calls = string.Join(" ← ", Frames.Take(chain).Select(x => x.Method));
        if (Frames.Length > chain)
            calls += " ← …";
        return $"{f.Where(root)} (in {calls})";
    }
}

/// <summary>
/// "Where did this node come from?" — opt-in recording of the call stack that constructed each
/// <see cref="SimObject"/>, reduced to the frames that live in the project's own code.
///
/// <para>On only in editor mode (<c>tools/bdv-editor</c>, <c>--editor</c>, or <c>BDV_EDITOR_TRACK=1</c>;
/// <c>BDV_EDITOR_TRACK=0</c> forces it off). Off, <see cref="Track"/> is a test of a <c>static readonly</c>
/// bool the JIT folds away. On, each construction walks the stack once (no file info), hashes the project
/// frames, and interns the site: file:line is resolved (a second, symbol-reading walk) only the first time
/// a call stack is seen, so a loop that builds 5 000 trees pays the expensive part once.</para>
/// </summary>
public static class CreationSites
{
    /// <summary>Recording is on for this run (decided once, before the first node is built).</summary>
    public static readonly bool Enabled = Decide();

    /// <summary>Project frames kept per site (innermost first).</summary>
    public const int MaxFrames = 8;

    private static readonly ConditionalWeakTable<SimObject, CreationSite> _sites = new();
    private static readonly Dictionary<ulong, CreationSite> _byKey = new();
    private static readonly Dictionary<Assembly, bool> _project = new();
    private static readonly Assembly _engine = typeof(SimObject).Assembly;
    private static readonly object _lock = new();

    /// <summary>Nodes recorded, distinct call stacks, and the total time spent recording.</summary>
    public static long Captured
    {
        get; private set;
    }
    public static int Unique
    {
        get
        {
            lock (_lock)
                return _byKey.Count;
        }
    }
    public static double TotalMs => _ticks * 1000.0 / Stopwatch.Frequency;
    public static double AvgMicros => Captured == 0 ? 0 : TotalMs * 1000.0 / Captured;
    private static long _ticks;

    /// <summary>The project root used to shorten file paths (the live host's target folder; else the
    /// common prefix of the files seen).</summary>
    public static string? ProjectRoot
    {
        get; set;
    }

    private static bool Decide()
    {
        var env = Environment.GetEnvironmentVariable("BDV_EDITOR_TRACK");
        if (env is "0" or "false")
            return false;
        if (env is "1" or "true")
            return true;
        try
        {
            if (Dev.LiveHosting.Host is { } h && h.TryGetValue("editor", out var e) && e is true)
                return true;
            var argv = Dev.LiveHosting.CommandLineArgs();
            return Array.IndexOf(argv, "--editor") >= 0;
        }
        catch { return false; }
    }

    /// <summary>Called from the <see cref="SimObject"/> constructor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Track(SimObject o)
    {
        if (Enabled)
            Capture(o);
    }

    /// <summary>The site that built <paramref name="o"/>, or null (recording off, or built by engine code alone).</summary>
    public static CreationSite? Of(SimObject o) => Enabled && _sites.TryGetValue(o, out var s) ? s : null;

    // ── other objects: three.js Object3D / Material / BufferGeometry of compiled web pages (Editor/Web/ThreeBridge.cs) ──
    private static readonly ConditionalWeakTable<object, CreationSite> _objSites = new();

    /// <summary>Called from the constructors of objects the editor shows without a node (three.js <c>Object3D</c>,
    /// <c>Material</c>, <c>BufferGeometry</c>): the same recording and budget as <see cref="Track"/>. The frames are the game's
    /// (a compiled web page's frames map to its <c>.ts</c> lines through <c>#line</c>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void TrackObject(object o)
    {
        if (Enabled)
            Capture(o);
    }

    /// <summary>The site that created <paramref name="o"/> (see <see cref="TrackObject"/>), or null.</summary>
    public static CreationSite? OfObject(object o) => Enabled && _objSites.TryGetValue(o, out var s) ? s : null;

    /// <summary>Every distinct site seen so far (for "find everything built here").</summary>
    public static List<CreationSite> All()
    {
        lock (_lock)
            return _byKey.Values.ToList();
    }

    // ── budget: bulk spawning at runtime must not stall the game ──
    // Everything is recorded during start-up (until the editor has shown ~2 s of frames: EndStartup). After that,
    // recording may use at most 20 ms of every 100 ms window; past it, 1 node in 16 is recorded (the rest count as
    // Skipped and show "not recorded (sampled)" in the inspector).
    private static bool _startup = true;
    private static long _windowStart, _windowTicks, _sampleCounter;
    private static readonly long WindowTicks = Stopwatch.Frequency / 10, BudgetTicks = Stopwatch.Frequency / 50;
    public static long Skipped
    {
        get; private set;
    }
    public static void EndStartup() => _startup = false;

    private enum FrameKind : byte
    {
        Other, Project, Host
    }
    private static readonly Dictionary<IntPtr, FrameKind> _kinds = new();

    private static FrameKind KindOf(MethodBase m)
    {
        var h = m.MethodHandle.Value;
        if (_kinds.TryGetValue(h, out var k))
            return k;
        Assembly asm;
        try
        {
            asm = m.Module.Assembly;
        }
        catch { return FrameKind.Other; }
        k = IsProject(asm) ? FrameKind.Project : asm.GetName().Name == "Live" ? FrameKind.Host : FrameKind.Other;
        _kinds[h] = k;
        return k;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Capture(object o)
    {
        long t0 = Stopwatch.GetTimestamp();
        if (t0 - _windowStart > WindowTicks)
        {
            _windowStart = t0;
            _windowTicks = 0;
        }
        if (!_startup && _windowTicks > BudgetTicks && (++_sampleCounter & 15) != 0)
        {
            Skipped++;
            return;
        }
        try
        {
            var st = new StackTrace(1, false);
            ulong key = 14695981039346656037UL;
            int taken = 0;
            Span<int> idx = stackalloc int[MaxFrames];
            int n = st.FrameCount;
            lock (_lock)
            {
                IntPtr prev = IntPtr.Zero;
                for (int i = 0; i < n && taken < MaxFrames; i++)
                {
                    var f = st.GetFrame(i);
                    var m = f?.GetMethod();
                    if (m == null)
                        continue;
                    var kind = KindOf(m);
                    if (kind != FrameKind.Project)
                    {
                        // The host's own frames (reflection invoke of Main) end the useful part of the stack.
                        if (kind == FrameKind.Host && taken > 0)
                            break;
                        continue;
                    }
                    // recursion (a model cloner copying a tree) collapses to one frame, so the chain reaches the callers
                    var h = m.MethodHandle.Value;
                    if (h == prev)
                        continue;
                    prev = h;
                    idx[taken++] = i;
                    key = (key ^ (ulong)m.MethodHandle.Value.ToInt64()) * 1099511628211UL;
                    key = (key ^ (ulong)(uint)f!.GetILOffset()) * 1099511628211UL;
                }
            }
            if (taken == 0)
                return;   // built entirely by engine code (scene roots, the loader's own helpers)
            CreationSite? site;
            lock (_lock)
            {
                if (!_byKey.TryGetValue(key, out site))
                {
                    site = Resolve(idx[..taken].ToArray());
                    _byKey[key] = site;
                }
                site.Count++;
                Captured++;
            }
            if (o is SimObject so)
                _sites.AddOrUpdate(so, site);
            else
                _objSites.AddOrUpdate(o, site);
        }
        catch { /* never break node construction */ }
        finally { long dt = Stopwatch.GetTimestamp() - t0; _ticks += dt; _windowTicks += dt; }
    }

    /// <summary>Second, symbol-reading walk — once per distinct call stack. Same depth as the first walk
    /// (we are still inside <see cref="Capture"/>), so frame indices line up.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static CreationSite Resolve(int[] frameIdx)
    {
        var st = new StackTrace(2, true);   // +1: this method
        var frames = new SiteFrame[frameIdx.Length];
        for (int k = 0; k < frameIdx.Length; k++)
        {
            var f = st.GetFrame(frameIdx[k]);
            var m = f?.GetMethod();
            string? file = f?.GetFileName();
            frames[k] = new SiteFrame(m != null ? PrettyMethod(m) : "?", string.IsNullOrEmpty(file) ? null : file,
                                      f?.GetFileLineNumber() ?? 0, f?.GetFileColumnNumber() ?? 0);
        }
        return new CreationSite(frames);
    }

    /// <summary>The engine's opt-in plugins (2026-12-14): their code was inside BdvEngine before the split, so their
    /// frames are engine frames — a three.js object the web plugin makes is "created at" the game line that asked for
    /// it.</summary>
    private static bool IsEnginePlugin(string assemblyName)
        => assemblyName is "BdvEngine.WebCompat" or "BdvEngine.Editor";

    private static bool IsProject(Assembly a)
    {
        if (ReferenceEquals(a, _engine))
            return false;
        if (_project.TryGetValue(a, out var v))
            return v;
        var name = a.GetName().Name ?? "";
        v = !a.IsDynamic
            && !name.StartsWith("System", StringComparison.Ordinal) && !name.StartsWith("Microsoft.", StringComparison.Ordinal)
            && !name.StartsWith("Silk.", StringComparison.Ordinal) && !name.StartsWith("ImGui", StringComparison.Ordinal)
            && !name.StartsWith("Stb", StringComparison.Ordinal) && name is not ("mscorlib" or "netstandard" or "Live" or "BdvEngine")
            && !IsEnginePlugin(name);
        _project[a] = v;
        return v;
    }

    /// <summary><c>Netherreign.GameViews.SyncChar</c> → <c>GameViews.SyncChar</c>; compiler-generated lambda,
    /// local-function, iterator and async names folded back to the method you wrote.</summary>
    /// <summary>"&lt;Outer&gt;rest" → ("Outer", "rest") with nested brackets ("&lt;&lt;Main&gt;$&gt;b__0_0" → "&lt;Main&gt;$").</summary>
    private static (string Outer, string Tail) SplitGenerated(string name)
    {
        int depth = 0;
        for (int i = 0; i < name.Length; i++)
        {
            if (name[i] == '<')
                depth++;
            else if (name[i] == '>' && --depth == 0)
                return (name[1..i], name[(i + 1)..]);
        }
        return (name, "");
    }

    private static string CleanName(string n)
    {
        while (n.StartsWith('<'))
            n = SplitGenerated(n).Outer;
        n = n.TrimEnd('$');
        return n == "Main" ? "top level" : n;
    }

    public static string PrettyMethod(MethodBase m)
    {
        var type = m.DeclaringType;
        string name = m.Name;
        // <Outer>b__3_0 (lambda) / <Outer>g__Local|3_0 (local function) / <<Main>$>b__0_0 (lambda in top-level statements)
        if (name.StartsWith('<'))
        {
            var (outerRaw, rest) = SplitGenerated(name);
            var outer = CleanName(outerRaw);
            int g = rest.IndexOf("g__", StringComparison.Ordinal);
            if (g >= 0)
            {
                int end = rest.IndexOf('|', g);
                name = outer + "." + (end > g ? rest[(g + 3)..end] : rest[(g + 3)..]);
            }
            else if (rest.StartsWith("b__", StringComparison.Ordinal))
                name = outer.Length > 0 ? outer + " \u03BB" : "\u03BB";
            else
                name = outer;   // the compiler-named method itself (top-level statements: <Main>$)
        }
        // walk out of display classes / state machines: <>c__DisplayClass5_0, <SyncChar>d__12
        while (type != null && type.Name.StartsWith('<'))
        {
            var tn = type.Name;
            int close = tn.IndexOf('>');
            if (name is "MoveNext" && close > 1)
                name = tn[1..close];   // async / iterator body
            type = type.DeclaringType;
        }
        if (type == null)
            return name;
        var tname = type.Name;
        int tick = tname.IndexOf('`');
        if (tick > 0)
            tname = tname[..tick];
        // compiled TypeScript (tsnet): a module's functions live in <ns>.<file>.__Module — show the module's file name
        if (tname == "__Module" && type.Namespace is { } ns)
            tname = ns[(ns.LastIndexOf('.') + 1)..];
        if (tname == "Program" && name.StartsWith("top level", StringComparison.Ordinal))
            return $"Program ({name})";
        return name == ".ctor" ? $"new {tname}" : $"{tname}.{name}";
    }

    /// <summary>Path relative to <paramref name="root"/> (or <see cref="ProjectRoot"/>), forward slashes.</summary>
    public static string Relative(string file, string? root = null)
    {
        root ??= ProjectRoot;
        if (string.IsNullOrEmpty(root))
            return Path.GetFileName(file);
        try
        {
            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            return rel.StartsWith("../../", StringComparison.Ordinal) ? file : rel;
        }
        catch { return file; }
    }
}

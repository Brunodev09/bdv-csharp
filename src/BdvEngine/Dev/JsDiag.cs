using System.Diagnostics;
using System.Text.Json.Nodes;

namespace BdvEngine.Js;

// 2026-12-14 (engine refactor): the run-time console's log — gap sites, uncaught errors, console.error / warn — lives in the
// engine: the F12 overlay (Dev/DevConsole.Overlay.cs) and the live host's /status show it in every program, with or without
// BdvEngine.WebCompat (whose JS runtime, Js/JsGaps.cs, writes to it). The namespace stays BdvEngine.Js.

/// <summary>
/// One <b>graceful engine gap</b> compiled into a program (docs/TSNET.md §12): a place where the TypeScript uses a member,
/// overload, conversion or built-in the engine / runtime lacks. tsnet compiles it to a dynamic path with JS semantics (a
/// missing property reads <c>undefined</c>, a missing method throws <c>TypeError: x.f is not a function</c> when the call
/// runs, a conversion is tried at run time) and gives it one of these: the generated <c>__Gaps</c> class holds one per site,
/// and the code at the site calls <see cref="Hit"/> each time it runs. The first hit adds the site to <see cref="JsDiag"/>.
/// </summary>
public sealed class JsGapSite
{
    /// <summary>The TypeScript file (absolute), 1-based line and column of the site.</summary>
    public readonly string File;
    public readonly int Line, Col;
    /// <summary>What is missing: <c>member</c> (a property / method the engine type lacks), <c>overload</c> (no engine overload
    /// takes the arguments), <c>conversion</c>, <c>builtin</c> (a runtime built-in method / member), <c>global</c>, <c>new</c>
    /// (an engine type that cannot be constructed), <c>readonly</c> (a write the engine refuses), <c>literal</c> (an object
    /// literal key for an engine type), <c>value</c> (an engine class / method used as a value).</summary>
    public readonly string Kind;
    /// <summary>The engine member or type involved (<c>Navigator.vibrate</c>, <c>Object3D.add</c>, <c>double → CanvasStyle</c>).</summary>
    public readonly string Member;
    /// <summary>The compile-time message (what <c>tsnet --strict</c> reports as an error).</summary>
    public readonly string Message;
    /// <summary>The expression as V8 prints it in a TypeError (<c>navigator.vibrate</c>), or the member.</summary>
    public readonly string Text;
    /// <summary>Times the site ran.</summary>
    public int Hits;
    /// <summary>What happened at run time, when worth saying (<c>TypeError: navigator.vibrate is not a function</c>).</summary>
    public volatile string? Outcome;

    public JsGapSite(string file, int line, int col, string kind, string member, string message, string? text = null)
    {
        File = file;
        Line = line;
        Col = col;
        Kind = kind;
        Member = member;
        Message = message;
        Text = text ?? member;
    }

    /// <summary>Count one run of the site (the first one is logged).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public void Hit()
    {
        if (Interlocked.Increment(ref Hits) == 1)
            JsDiag.GapHit(this);
    }

    /// <summary><c>file:line:col</c>.</summary>
    public string Where => $"{File}:{Line}:{Col}";
    public override string ToString() => $"{Where}: {Kind}: {Message}";
}

/// <summary>Severity of a <see cref="JsDiagEntry"/>.</summary>
public enum JsDiagLevel
{
    Gap, Error, Warn
}

/// <summary>One line of the run-time console (<see cref="JsDiag"/>): a gap site that ran, an uncaught error, a
/// <c>console.error</c> / <c>console.warn</c> message. Repeats are counted on the entry.</summary>
public sealed class JsDiagEntry
{
    public int Id;
    public JsDiagLevel Level;
    /// <summary><c>gap</c>, <c>uncaught</c>, <c>rejection</c>, <c>console.error</c>, <c>console.warn</c>.</summary>
    public string Source = "";
    /// <summary>The gap's kind (<see cref="JsGapSite.Kind"/>) or the error's name (<c>TypeError</c>), when known.</summary>
    public string? Kind;
    /// <summary>The TypeScript location: the gap site, or the first frame of the stack in a .ts file (null when unknown).</summary>
    public string? File;
    public int Line, Col;
    public string? Member;
    public string Message = "";
    /// <summary>Gap: what happened at run time; error: where it was caught (<c>'click' listener</c>).</summary>
    public string? Note;
    public string? Stack;
    public int FirstFrame;
    public double FirstMs;
    /// <summary>The gap site (its hit count is <see cref="Count"/>).</summary>
    public JsGapSite? Site;
    internal int _count;
    /// <summary>Times it happened (a gap site: its hits).</summary>
    public int Count => Site?.Hits ?? _count;
    public string Where => File == null ? "" : Col > 0 ? $"{File}:{Line}:{Col}" : $"{File}:{Line}";
}

/// <summary>
/// The run-time console of a compiled TypeScript program: graceful gap sites the first time each one runs (then their hit
/// counts), uncaught errors and unhandled rejections, and the page's <c>console.error</c> / <c>console.warn</c>. The editor's
/// Console (category Gaps), the in-game overlay console (F12), the live host's <c>/status</c> (<c>"console"</c>) and the
/// summary printed on exit read it. Thread-safe (workers log too).
/// </summary>
public static class JsDiag
{
    private static readonly object _lock = new();
    private static readonly List<JsDiagEntry> _entries = new();
    private static readonly Dictionary<string, JsDiagEntry> _byKey = new();
    private static readonly List<JsGapSite> _compiled = new();
    private static readonly Stopwatch _clock = Stopwatch.StartNew();
    private static int _version, _dropped;
    /// <summary>Distinct entries kept (repeats only count); later distinct messages are counted in <see cref="Dropped"/>.</summary>
    public const int MaxEntries = 2000;

    /// <summary>Bumped on every change (new entry, hit count, outcome): readers redraw when it moved.</summary>
    public static int Version => Volatile.Read(ref _version);
    /// <summary>The current frame number for <see cref="JsDiagEntry.FirstFrame"/> (the web host sets it).</summary>
    public static Func<int>? FrameSource;
    /// <summary>Called (outside the lock) for every new entry.</summary>
    public static event Action<JsDiagEntry>? Added;
    /// <summary>Messages not kept because <see cref="MaxEntries"/> distinct ones were logged.</summary>
    public static int Dropped => _dropped;

    /// <summary>The program's compiled gap sites (<c>__Gaps</c>; registered when its modules initialise).</summary>
    public static void Register(IEnumerable<JsGapSite> sites)
    {
        lock (_lock)
        foreach (var s in sites)
        if (!_compiled.Contains(s))
            _compiled.Add(s);
        Interlocked.Increment(ref _version);
    }
    public static IReadOnlyList<JsGapSite> CompiledSites
    {
        get
        {
            lock (_lock)
                return _compiled.ToList();
        }
    }

    internal static void GapHit(JsGapSite s)
    {
        var e = new JsDiagEntry { Level = JsDiagLevel.Gap, Source = "gap", Kind = s.Kind, File = s.File, Line = s.Line, Col = s.Col, Member = s.Member, Message = s.Message, Site = s, Note = s.Outcome };
        Add("gap|" + s.Where + "|" + s.Message, e, out _);
        // one terminal line per site, the first time it runs (BDV_GAPS_QUIET=1: none)
        if (!_quiet)
        {
            string where = RelativeTo != null ? Path.GetRelativePath(RelativeTo, s.File) : s.File;
            try
            {
                System.Console.Error.WriteLine($"[gap] {where}:{s.Line}:{s.Col}: {s.Message} (graceful engine gap: logged once; F12 / the editor's Console list it)");
            }
            catch { }
        }
    }
    private static readonly bool _quiet = Environment.GetEnvironmentVariable("BDV_GAPS_QUIET") == "1";
    /// <summary>Paths in the terminal lines and the summary are relative to this (the web host sets the project dir).</summary>
    public static string? RelativeTo;
    internal static void GapOutcome(JsGapSite s)
    {
        lock (_lock)
        if (_byKey.TryGetValue("gap|" + s.Where + "|" + s.Message, out var e))
            e.Note = s.Outcome;
        Interlocked.Increment(ref _version);
    }

    /// <summary>An uncaught error (<paramref name="source"/> <c>uncaught</c> / <c>rejection</c>), <c>console.error</c> or
    /// <c>console.warn</c>: logged once per message and location, repeats counted.</summary>
    public static JsDiagEntry Log(JsDiagLevel level, string source, string message, string? kind = null, string? note = null, Exception? e = null, string? stack = null)
    {
        string? file = null;
        int line = 0;
        string? st = stack;
        if (e != null)
        {
            st ??= e.StackTrace;
            (file, line) = TsFrame(new StackTrace(e, true));
        }
        string key = source + "|" + message + "|" + (file ?? "") + ":" + line;
        lock (_lock)
        {
            if (_byKey.TryGetValue(key, out var old))
            {
                old._count++;
                Interlocked.Increment(ref _version);
                return old;
            }
        }
        var en = new JsDiagEntry { Level = level, Source = source, Kind = kind, File = file, Line = line, Message = message, Note = note, Stack = st, _count = 1 };
        Add(key, en, out var existing);
        return existing ?? en;
    }

    /// <summary><c>console.error</c> / <c>console.warn</c> from page code: the TS location of the call (the first frame in a
    /// .ts file, read once per distinct message).</summary>
    public static void ConsoleMessage(bool error, string message)
    {
        string source = error ? "console.error" : "console.warn";
        string pre = source + "|" + message + "|";
        lock (_lock)
        {
            if (_lastConsole.TryGetValue(pre, out var old))
            {
                old._count++;
                Interlocked.Increment(ref _version);
                return;
            }
        }
        var (file, line) = TsFrame(new StackTrace(2, true));
        var en = new JsDiagEntry { Level = error ? JsDiagLevel.Error : JsDiagLevel.Warn, Source = source, File = file, Line = line, Message = message, _count = 1 };
        Add(pre + (file ?? "") + ":" + line, en, out var existing);
        lock (_lock)
            _lastConsole[pre] = existing ?? en;
    }
    private static readonly Dictionary<string, JsDiagEntry> _lastConsole = new();

    private static void Add(string key, JsDiagEntry e, out JsDiagEntry? existing)
    {
        existing = null;
        lock (_lock)
        {
            if (_byKey.TryGetValue(key, out var old))
            {
                old._count++;
                existing = old;
                Interlocked.Increment(ref _version);
                return;
            }
            if (_entries.Count >= MaxEntries && e.Level != JsDiagLevel.Gap)
            {
                _dropped++;
                Interlocked.Increment(ref _version);
                return;
            }
            e.Id = _entries.Count + 1;
            try
            {
                e.FirstFrame = FrameSource?.Invoke() ?? 0;
            }
            catch { }
            e.FirstMs = Math.Round(_clock.Elapsed.TotalMilliseconds, 1);
            _entries.Add(e);
            _byKey[key] = e;
        }
        Interlocked.Increment(ref _version);
        try
        {
            Added?.Invoke(e);
        }
        catch { }
    }

    /// <summary>The first stack frame in a TypeScript file (compiled code maps to its .ts through #line).</summary>
    public static (string? File, int Line) TsFrame(StackTrace st)
    {
        try
        {
            foreach (var f in st.GetFrames())
            {
                var fn = f.GetFileName();
                if (fn != null && (fn.EndsWith(".ts", StringComparison.Ordinal) || fn.EndsWith(".tsx", StringComparison.Ordinal) || fn.EndsWith(".mts", StringComparison.Ordinal)))
                    return (fn, f.GetFileLineNumber());
            }
        }
        catch { }
        return (null, 0);
    }

    /// <summary>A copy of the entries, oldest first.</summary>
    public static List<JsDiagEntry> Snapshot()
    {
        lock (_lock)
            return _entries.ToList();
    }

    /// <summary>Gap sites that ran, their hits, uncaught errors + console.error messages, console.warn messages (distinct
    /// entries, repeats in their counts).</summary>
    public static (int Gaps, int GapHits, int Errors, int Warnings) Counts()
    {
        int g = 0, h = 0, er = 0, w = 0;
        lock (_lock)
            foreach (var e in _entries)
                switch (e.Level)
                {
                    case JsDiagLevel.Gap:
                        g++;
                        h += e.Count;
                        break;
                    case JsDiagLevel.Error:
                        er++;
                        break;
                    case JsDiagLevel.Warn:
                        w++;
                        break;
                }
        return (g, h, er, w);
    }

    /// <summary>Forget everything logged (the compiled sites stay; their hit counts restart).</summary>
    public static void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _byKey.Clear();
            _lastConsole.Clear();
            _dropped = 0;
            foreach (var s in _compiled)
            {
                s.Hits = 0;
                s.Outcome = null;
            }
        }
        Interlocked.Increment(ref _version);
    }

    /// <summary>The console as JSON (the live host's / web host's <c>/status</c> <c>"console"</c>): counts, then up to
    /// <paramref name="max"/> entries (gaps first).</summary>
    public static JsonObject ToJson(int max = 200)
    {
        var (g, h, er, w) = Counts();
        var list = Snapshot().OrderBy(e => e.Level).ThenBy(e => e.Id).Take(max);
        var arr = new JsonArray();
        foreach (var e in list)
        {
            var o = new JsonObject
            {
                ["id"] = e.Id,
                ["level"] = e.Level.ToString().ToLowerInvariant(),
                ["source"] = e.Source,
                ["count"] = e.Count,
                ["message"] = e.Message,
                ["firstFrame"] = e.FirstFrame,
                ["firstMs"] = e.FirstMs,
            };
            if (e.Kind != null)
                o["kind"] = e.Kind;
            if (e.Member != null)
                o["member"] = e.Member;
            if (e.File != null)
            {
                o["file"] = e.File;
                o["line"] = e.Line;
                o["col"] = e.Col;
                o["site"] = e.Where;
            }
            if (e.Note != null)
                o["note"] = e.Note;
            arr.Add(o);
        }
        return new JsonObject
        {
            ["gaps"] = g,
            ["gapHits"] = h,
            ["errors"] = er,
            ["warnings"] = w,
            ["compiledGapSites"] = CompiledSites.Count,
            ["dropped"] = _dropped,
            ["entries"] = arr,
        };
    }

    /// <summary>The summary printed when a run exits: one line of counts, then the gap sites and errors (at most
    /// <paramref name="max"/> lines).</summary>
    public static string Summary(string? relativeTo = null, int max = 30)
    {
        var (g, h, er, w) = Counts();
        var sb = new System.Text.StringBuilder();
        sb.Append($"tsnet: run-time console: {g} gap site{(g == 1 ? "" : "s")} hit ({h} hit{(h == 1 ? "" : "s")}), {er} error{(er == 1 ? "" : "s")}, {w} warning{(w == 1 ? "" : "s")}");
        int compiled = CompiledSites.Count;
        if (compiled > 0)
            sb.Append($"; {compiled} gap site{(compiled == 1 ? "" : "s")} compiled");
        int n = 0;
        foreach (var e in Snapshot().Where(e => e.Level != JsDiagLevel.Warn).OrderBy(e => e.Level).ThenBy(e => e.Id))
        {
            if (n++ >= max)
            {
                sb.Append("\n  …");
                break;
            }
            string where = e.File == null ? "" : (relativeTo != null ? Path.GetRelativePath(relativeTo, e.File) : e.File) + ":" + e.Line + (e.Col > 0 ? ":" + e.Col : "") + "  ";
            sb.Append($"\n  {(e.Level == JsDiagLevel.Gap ? "gap  " : "error")} {where}{e.Message}{(e.Note != null ? "  → " + e.Note : "")}  ×{e.Count}");
        }
        return sb.ToString();
    }
}

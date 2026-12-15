using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Silk.NET.Maths;
using Silk.NET.Windowing;

namespace BdvLive;

sealed class HostOptions
{
    public string? TargetSpec;
    public List<string> AppArgs = new();
    public int Port = 5320;
    public bool Offscreen;
    public float Dpr = 1f;
    public bool DprSet;
    public bool? Mute;
    public bool Optimize = true;
    public bool Idle = true;
    public int MaxMemMb = 6000;
    public int PollMs = 200;
    /// <summary>Editor host (tools/bdv-editor): the run shows the docked editor filling the window (or a headless
    /// --size target), the window is resizable, frames keep stepping, /editor/* endpoints are served.</summary>
    public bool Editor;
    public int EditorW = 1600, EditorH = 1000;
    /// <summary><c>--hidden</c> / <c>BDV_HIDDEN=1</c>: the host's window is created invisible and the app stays out of the Dock;
    /// everything else (frames, presenting, /status, /editor/*, shots) is as with a window. For automated runs.</summary>
    public bool Hidden = Environment.GetEnvironmentVariable("BDV_HIDDEN") is "1" or "true" or "yes";
}

abstract class Command
{
    public readonly TaskCompletionSource<string> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly Stopwatch Clock = Stopwatch.StartNew();
    public int Phase;
    public int RunId;
    public bool Restarted;
    public int BuildBefore;
}

sealed class ShotCommand : Command
{
    public string Out = "";
    public int? Frames;
    public string? Size;
    public double Dt = 1.0 / 60.0;
    /// <summary>keep=1: continue the running program (N more frames from where it is) instead of restarting it.</summary>
    public bool Keep;
    /// <summary>null = the host's current args (the HTTP query had neither args= nor arg=).</summary>
    public string[]? Args;
    public int N;   // resolved frame count
    /// <summary>A --keep shot: it continued the program the previous shot showed (false: it could not, see <see cref="KeepNote"/>).</summary>
    public bool Kept;
    public string? KeepNote;
}

sealed class RunCommand : Command
{
    public string? Target;
    public string[]? Args;
    public string Wait = "load";   // load | exit
    public int MaxFrames = 100_000;
    public double Dt = 1.0 / 60.0;
}

sealed class StopCommand : Command { }

/// <summary>An /editor/* request: run on the main thread between frames by the run's editor (or the host for
/// host-level ones: reload, frames).</summary>
sealed class EditorCommand : Command
{
    public string Name = "";
    public Dictionary<string, string> Query = new();
    /// <summary>reload: the run that was up when it was asked (the reply waits for a newer one). Not <see cref="Command.RunId"/>,
    /// which makes the host answer the command when that run ends — and the old run always ends on a reload.</summary>
    public int ReloadFrom;
}

/// <summary>
/// The live host's main loop. Single-threaded where it matters (GL, the program): HTTP requests and file
/// changes only enqueue/flag work that the main thread picks up between frames.
/// </summary>
sealed class LiveHost
{
    private readonly HostOptions O;
    private readonly ConsoleTee _tee;
    private Target _target;
    private LiveCompiler _compiler;
    /// <summary>The target's TypeScript scripts (null until a build finds some).</summary>
    private TsScripts? _ts;
    /// <summary>A web project's game build (tsnet web → Roslyn), null for other targets.</summary>
    private TsWeb? _web;

    // build state (main thread)
    private BuildResult? _good, _last;
    private Task<BuildResult>? _compiling;
    private Snapshot? _compilingSnap, _builtSnap;
    private volatile Snapshot? _seen;
    private long _lastChangeTicks;
    private readonly object _watchLock = new();
    // standard projects (project.json): their *.json data (scenes, resources, project.json) changes the program without a
    // recompile. A plain host restarts the run on such an edit (and a shot's run identity includes it, so bdv-shot is never
    // stale); an editor host does not — the editor saves those files itself and the run re-reads them in-process
    // (Resources.WatchForChanges).
    private volatile int _dataStampSeen;
    private long _dataChangeTicks;

    // runs
    private string[] _args;
    private RunSpec? _pendingLaunch;
    private RunState? _run;
    private int _runSeq;
    /// <summary>The run the last shot captured (or /run launched): what a --keep shot means by "the running program".</summary>
    private int _lastServedRun;
    /// <summary>The last program run that ended, and how ("stopped (build 5: …)", "CRASHED: …"): told to a --keep shot that finds it gone.</summary>
    private (int Id, string What) _lastEnded;
    /// <summary>[wyrdmark-kernel] The identity (<see cref="RunSpec.Identity"/>) of the last run that CRASHED, and how: a headless
    /// host's /eval does not start that same program again (2026-11-26: every eval crashed its run and every next eval started
    /// a fresh one — hundreds of runs whose load contexts never unloaded, a 21 GB footprint). A new build, other arguments, a
    /// data change or an explicit /run starts it again.</summary>
    private volatile string? _crashedIdentity, _crashedWhy;
    private string? _idleText;
    private bool _launchIdle;
    /// <summary>Editor host: idle runs show the Project Manager (no project open, or the next one is opening).</summary>
    private bool _managerMode;
    private readonly List<WeakReference> _unloaded = new();
    private readonly List<(int Run, WeakReference Alc)> _leakDiag = new();
    private long _gcDueTicks;
    private byte[]? _readBuf;

    // commands
    private readonly ConcurrentQueue<Command> _inbox = new();
    private Command? _active;
    private readonly AutoResetEvent _signal = new(false);
    private volatile bool _quit;
    public int ExitCode { get; private set; }

    private Presenter? _presenter;
    private readonly Stopwatch _uptime = Stopwatch.StartNew();
    private readonly bool _argsHookWorks;
    private readonly Assembly? _hostEntryAssembly = Assembly.GetEntryAssembly();   // captured before any run replaces it
    private readonly string _launchCwd;   // relative /run?target= paths resolve here (a run changes the process cwd)

    public LiveHost(HostOptions o, ConsoleTee tee)
    {
        O = o;
        _tee = tee;
        _target = o.TargetSpec == null ? Target.None(Directory.GetCurrentDirectory()) : Target.Resolve(o.TargetSpec, Directory.GetCurrentDirectory());
        _launchCwd = Directory.GetCurrentDirectory();
        _compiler = new LiveCompiler(_target, o.Optimize);
        _args = o.AppArgs.ToArray();
        if (_args.Length == 0) _args = DefaultArgs(_target);
        if (o.Offscreen && !o.Editor && !HasShot(_args)) _args = _args.Concat(new[] { "--shot", PlaceholderShot() }).ToArray();
        var original = Environment.GetCommandLineArgs();
        _argsHookWorks = Proc.SetCommandLine(new[] { "probe" });
        Proc.SetCommandLine(original);
    }

    /// <summary>The app args a target starts with when none are given: a web project's project.json <c>"args"</c>.</summary>
    private static string[] DefaultArgs(Target t) => t.IsWeb && t.WebArgs.Length > 0 ? Proc.SplitArgs(t.WebArgs) : Array.Empty<string>();

    public string TargetPath => _target.IsNone ? "(project manager)" : _target.Path;
    public string TargetKind => _target.Kind;
    public int Port => O.Port;
    public void SetPort(int port) { O.Port = port; if (O.Offscreen && !O.Editor) _args = ReplaceShot(_args, PlaceholderShot()); }
    private static string[] ReplaceShot(string[] a, string path) { var l = a.ToList(); int i = l.IndexOf("--shot"); if (i >= 0 && i + 1 < l.Count) l[i + 1] = path; return l.ToArray(); }

    private void UpdateTitle()
    {
        if (_presenter == null || O.Offscreen) return;
        var last = _last;
        string state = _compiling != null ? "compiling…" : last == null ? "" : last.Success ? $"build {last.Id} ok" : $"build {last.Id}: {last.Errors.Count} error(s)";
        var app = O.Editor ? "BdvEditor" : "BdvLive";
        if (_target.IsNone) state = "Project Manager";
        try { _presenter.Window.Title = $"{app} — {(_target.IsNone ? "" : Path.GetFileName(_target.Path) + " — ")}{state}   (:{O.Port})"; } catch { }
    }

    private string PlaceholderShot() => Path.Combine(Path.GetTempPath(), $"bdv-live-{O.Port}.png");
    private static bool HasShot(string[] a) => Array.IndexOf(a, "--shot") >= 0;

    public void Enqueue(Command c) { _inbox.Enqueue(c); _signal.Set(); }
    public void RequestQuit() { _quit = true; _signal.Set(); }

    // ═════════════════════════════════════════════════════════════════════
    //  main loop
    // ═════════════════════════════════════════════════════════════════════

    public void Run()
    {
        if (_target.IsNone) Log("no project: the Project Manager (open or create a project there, or /run?target=<dir>)");
        else Log($"target {_target.Kind} {_target.Path}  (cwd for runs: {_target.WorkingDirectory})");
        foreach (var n in _target.Notes) Log("note: " + n);
        if (!_argsHookWorks) Log("note: Environment.GetCommandLineArgs override unavailable — engine flags read via LiveHosting only");
        var watcher = new Thread(WatchLoop) { IsBackground = true, Name = "bdv-live-watch" };
        _seen = TakeSnapshot();
        _dataStampSeen = _seen.Data;
        watcher.Start();

        _presenter = O.Editor
            ? new Presenter(_target.IsNone ? "BdvEditor — Project Manager" : $"BdvEditor — {Path.GetFileName(_target.Path)}", O.EditorW, O.EditorH, visible: !O.Offscreen && !O.Hidden)
            : new Presenter($"BdvLive — {Path.GetFileName(_target.Path)}", 1280, 720, visible: !O.Offscreen && !O.Hidden);
        if (O.Offscreen || O.Hidden) Proc.HideFromDock();

        MaybeCompile(force: true);
        if (_target.IsNone) { _managerMode = true; _launchIdle = true; }
        while (!_quit)
        {
            Tick(inDrive: false);
            if (_quit) break;
            var next = NextLaunch();
            if (next != null) { Launch(next); continue; }
            Housekeeping();
            if (!O.Offscreen && _run == null)
            {
                // editor: keep showing the last frame while the next build loads (no black flash on every save)
                if (O.Editor && _lastWasSurface && _surface != IntPtr.Zero) { _presenter.ShowSurface(_surface, _surfW, _surfH, dim: true); }
                else if (O.Editor && _readBuf != null && _lastW > 0) { _presenter.Show(_readBuf, _lastW, _lastH, dim: true); }
                else _presenter.Clear(0.06f, 0.065f, 0.08f);   // vsync-paced
            }
            else _signal.WaitOne(15);
        }
        _presenter.Dispose();
        Log("bye");
    }

    private RunSpec? NextLaunch()
    {
        if (_pendingLaunch != null) { var p = _pendingLaunch; _pendingLaunch = null; return p; }
        // the idle run (a window that says what happened) — also for a headless editor host: the editor lives in it, so
        // after a self-test view exits the editor (and its /editor/* API, "Back to game") stays up
        if ((!O.Offscreen || O.Editor) && (O.Idle || _managerMode) && _launchIdle && _active == null) { _launchIdle = false; return new RunSpec { Manager = O.Editor && _managerMode }; }
        return null;
    }

    private void Tick(bool inDrive)
    {
        PumpEvents();
        HandleCompile();
        MaybeCompile(force: false);
        MaybeRestartForData();
        if (_active == null && _inbox.TryDequeue(out var c)) { _active = c; c.BuildBefore = _last?.Id ?? 0; }
        if (_active != null) Advance(_active, inDrive);
    }

    /// <summary>A standard project's JSON changed and the run (not an editor) was started before that: restart it on the
    /// same build. (Shots compare run identities, which include the data stamp, so they restart by themselves.)</summary>
    private void MaybeRestartForData()
    {
        if (O.Editor || _active != null || _compiling != null || _pendingLaunch != null || _good == null) return;
        var run = _run;
        if (run == null || run.IsIdle || run.Ended || run.StopRequested || !run.Loaded || run.Spec.DataStamp == 0) return;
        if (run.Spec.DataStamp == _dataStampSeen || Pinned(run)) return;
        if (Stopwatch.GetElapsedTime(Interlocked.Read(ref _dataChangeTicks)).TotalMilliseconds < 150) return;   // multi-file saves
        Log("project data (*.json) changed: restarting the run (no recompile)");
        _pendingLaunch = Spec(_good);
        run.StopRequested = true;
        run.StopReason = "project data (*.json) changed";
    }

    /// <summary>A headless host leaves a program that --keep shots are driving alone when the code / engine / data change:
    /// a visible host reloads on save as always; the next shot without --keep (or /run) restarts it on the new build.</summary>
    private bool Pinned(RunState run) => run.Kept && O.Offscreen && !O.Editor;

    /// <summary>A launch of <paramref name="build"/> with the current arguments and data stamp.</summary>
    private RunSpec Spec(BuildResult build) => new() { Build = build, Args = _args, DataStamp = O.Editor ? 0 : _dataStampSeen };

    private void PumpEvents()
    {
        try
        {
            _presenter?.Window.DoEvents();
            if (_presenter != null && _presenter.Window.IsClosing) { Log("window closed"); _quit = true; }
        }
        catch (Exception e) { Log("events: " + e.Message); }
    }

    private void Housekeeping()
    {
        if (_gcDueTicks != 0 && Stopwatch.GetTimestamp() > _gcDueTicks && _active == null)
        {
            _gcDueTicks = 0;
            // Unloading a context takes a few collections (the loader allocator is finalized first).
            for (int i = 0; i < 8 && _unloaded.Any(w => w.IsAlive); i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            _unloaded.RemoveAll(w => !w.IsAlive);
            bool anyAlive = false;
            foreach (var d in _leakDiag.Where(d => d.Alc.IsAlive))
            {
                anyAlive = true;
                Log($"warning: run {d.Run}'s load context is still referenced after GC (a static cache outside the run holds one of its types) — `Live leaktest <target> -- <args>` finds the path");
            }
            // [malleus-glue] BDV_LIVE_LEAKROOTS=1: name the static that holds it right here (paths the leaktest cannot reach: evals, reloads)
            if (anyAlive && Environment.GetEnvironmentVariable("BDV_LIVE_LEAKROOTS") == "1")
                LeakTest.FindRoots(_leakDiag.Select(d => d.Alc.Target).OfType<System.Runtime.Loader.AssemblyLoadContext>().ToHashSet());
            _leakDiag.Clear();
            long mb = HostGuard.FootprintMb();   // [wyrdmark-kernel] the physical footprint (compressed + swapped included), not RSS
            if (mb > O.MaxMemMb && _run == null)
            {
                Log($"memory {mb} MB > --max-mem {O.MaxMemMb} MB: exiting with code 75 so the wrapper restarts a fresh host");
                ExitCode = 75;
                _quit = true;
            }
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  watching + compiling
    // ═════════════════════════════════════════════════════════════════════

    private sealed class Snapshot
    {
        public Dictionary<string, long> Sources = new(StringComparer.Ordinal);
        /// <summary>TypeScript scripts (and tsconfig.json) of a project with TS scripts: a change rebuilds (TsScripts).</summary>
        public Dictionary<string, long> Ts = new(StringComparer.Ordinal);
        public long Settings, Engine;
        public int Data;   // not part of SameAs: data edits restart runs without a recompile
        public bool SameAs(Snapshot? o)
        {
            if (o == null || o.Settings != Settings || o.Engine != Engine || o.Sources.Count != Sources.Count || o.Ts.Count != Ts.Count) return false;
            foreach (var (k, v) in Sources) if (!o.Sources.TryGetValue(k, out var ov) || ov != v) return false;
            foreach (var (k, v) in Ts) if (!o.Ts.TryGetValue(k, out var ov) || ov != v) return false;
            return true;
        }
    }

    private static long Stamp(string f)
    {
        try { var fi = new FileInfo(f); return fi.Exists ? fi.LastWriteTimeUtc.Ticks ^ (fi.Length << 1) : 0; }
        catch { return 0; }
    }

    private Snapshot TakeSnapshot()
    {
        var s = new Snapshot();
        Target t = _target;
        foreach (var f in t.SourceFiles()) s.Sources[f] = Stamp(f);
        if (t.IsWeb) foreach (var f in TsWeb.WatchFiles(t)) s.Ts[f] = Stamp(f);   // the game's sources (page reload on save)
        else if (TsScripts.Has(t)) foreach (var f in TsScripts.WatchFiles(t)) s.Ts[f] = Stamp(f);
        if (t.ProjectFile != null) s.Settings = Stamp(t.ProjectFile);
        foreach (var p in t.Settings.PropsFiles) s.Settings = s.Settings * 31 + Stamp(p);
        s.Engine = Stamp(Path.Combine(AppContext.BaseDirectory, "BdvEngine.dll"));   // a rebuilt engine reloads too
        s.Data = DataStamp(t);
        return s;
    }

    /// <summary>A combined stamp of a standard project's *.json files (0 for other targets). Skips bin/obj, hidden and
    /// symlinked folders (asset trees).</summary>
    private static int DataStamp(Target t)
    {
        if (t.IsSketch || t.IsNone || !File.Exists(Path.Combine(t.Path, "project.json"))) return 0;
        long h = 17;
        int n = 0;
        var stack = new Stack<string>();
        stack.Push(t.Path);
        while (stack.Count > 0 && n < 4000)
        {
            var d = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(d, "*.json"); dirs = Directory.GetDirectories(d); }
            catch { continue; }
            Array.Sort(files, StringComparer.Ordinal);
            foreach (var f in files) { h = h * 31 + Stamp(f) + f.Length; n++; }
            foreach (var sub in dirs)
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules") continue;
                try { if (new DirectoryInfo(sub).LinkTarget != null) continue; } catch { continue; }
                stack.Push(sub);
            }
        }
        return (int)(h ^ (h >> 32)) | 1;
    }

    private void WatchLoop()
    {
        while (!_quit)
        {
            Thread.Sleep(O.PollMs);
            try { PollNow(); } catch { /* transient */ }
            try { EngineWatch.Poll(Log); } catch { /* transient */ }
        }
    }

    /// <summary>Re-stat the target's files now (also called synchronously before every shot).</summary>
    private void PollNow()
    {
        lock (_watchLock)
        {
            var snap = TakeSnapshot();
            if (!snap.SameAs(_seen))
            {
                _seen = snap;
                Interlocked.Exchange(ref _lastChangeTicks, Stopwatch.GetTimestamp());
                _signal.Set();
            }
            if (snap.Data != _dataStampSeen)
            {
                _seen = snap;
                _dataStampSeen = snap.Data;
                Interlocked.Exchange(ref _dataChangeTicks, Stopwatch.GetTimestamp());
                _signal.Set();
            }
        }
    }

    private bool BuildCurrent => _compiling == null && _seen != null && _seen.SameAs(_builtSnap);

    // ── hot-reload timing (save → page up), kept for /status "reloads" ──
    private long _compileChangeTicks, _builtAt;
    private readonly List<JsonObject> _reload = new();
    /// <summary>The run that a save started (its build id), waiting for its first frame: the measurement is completed there.</summary>
    private (int Build, long ChangeTicks, double BuildMs, double TsMs)? _pendingReload;

    private void MaybeCompile(bool force)
    {
        if (_compiling != null || _target.IsNone) return;
        var seen = _seen;
        if (seen == null || seen.SameAs(_builtSnap)) return;
        double sinceChange = Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastChangeTicks)).TotalMilliseconds;
        if (!force && sinceChange < 60) return;   // let an editor finish writing (multi-file saves)
        if (_builtSnap != null && seen.Engine != _builtSnap.Engine) Log("engine rebuilt: recompiling against the new BdvEngine.dll");
        if (_builtSnap != null && seen.Settings != _builtSnap.Settings)
        {
            Log("project settings changed: full rebuild");
            _target.Reload();
            _compiler.Reset();
            lock (_watchLock) { seen = _seen = TakeSnapshot(); }
        }
        _compilingSnap = seen;
        _compileChangeTicks = force && _builtSnap == null ? Stopwatch.GetTimestamp() : Interlocked.Read(ref _lastChangeTicks);
        var sources = seen.Sources;
        var compiler = _compiler;
        // TypeScript scripts / a web project's game: tsnet first, then one Roslyn build of the project's C# and the generated C#
        var web = _target.IsWeb ? (_web ??= new TsWeb(_target)) : null;
        var ts = web == null && seen.Ts.Count > 0 ? (_ts ??= new TsScripts(_target)) : null;
        _compiling = Task.Run(() => web != null ? web.Build(compiler, sources) : ts != null ? ts.Build(compiler, sources) : compiler.Build(sources));
        UpdateTitle();
    }

    private void HandleCompile()
    {
        if (_compiling == null || !_compiling.IsCompleted) return;
        BuildResult r;
        try { r = _compiling.Result; }
        catch (Exception e)
        {
            r = new BuildResult { Success = false, Errors = { "compiler crashed: " + (e.InnerException ?? e) } };
        }
        _compiling = null;
        _builtSnap = _compilingSnap;
        _last = r;
        UpdateTitle();
        if (r.Success)
        {
            _good = r;
            _builtAt = Stopwatch.GetTimestamp();
            if (_compileChangeTicks != 0) _pendingReload = (r.Id, _compileChangeTicks, r.Ms, r.TsMs);
            Log($"build {r.Id} ok  {r.Ms:0} ms  ({(r.TsMs > 0 ? $"tsnet {r.TsMs:0} ms, " : "")}{r.Reparsed}/{r.Files} files parsed {r.ParseMs:0} ms, emit {r.EmitMs:0} ms" +
                (r.GenMs > 1 ? $", generators {r.GenMs:0} ms" : "") + (r.Warnings > 0 ? $", {r.Warnings} warnings" : "") + ")");
            // Eager restart: the new build starts loading right away (a running visible app reloads; a headless
            // host pre-loads so the next shot only has to step frames).
            if (_run is { } held && !held.StopRequested && Pinned(held))
                Log($"build {r.Id}: run {held.Id} keeps running build {held.Spec.Build?.Id} (--keep shots drive it); the next shot without --keep restarts it on build {r.Id}");
            else if (_active == null || _active.Phase < 2)
            {
                _pendingLaunch = Spec(r);
                if (_run != null) { _run.StopRequested = true; _run.StopReason ??= $"build {r.Id}: the code or the engine changed"; }
            }
        }
        else
        {
            Log($"build {r.Id} FAILED  {r.Ms:0} ms — {r.Errors.Count} error(s){(_good != null ? "; the last good build keeps running" : "")}");
            foreach (var e in r.Errors.Take(30)) Console.Error.WriteLine("  " + e);
            if (r.Errors.Count > 30) Console.Error.WriteLine($"  ... {r.Errors.Count - 30} more");
            if (_run == null && (!O.Offscreen || O.Editor)) _launchIdle = true;
        }
    }

    private string? OverlayText()
    {
        var last = _last;
        if (last != null && !last.Success)
        {
            // (ASCII only: the overlay is drawn with ImGui's default font)
            var head = _good != null ? "compile error - showing the last good build" : "compile error";
            return head + "\n" + string.Join("\n", last.Errors.Take(14)) + (last.Errors.Count > 14 ? $"\n... {last.Errors.Count - 14} more" : "");
        }
        return _run?.IsIdle == true ? _idleText : null;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  running the program
    // ═════════════════════════════════════════════════════════════════════

    private void Launch(RunSpec spec)
    {
        var run = new RunState { Id = ++_runSeq, Spec = spec, ConsoleMark = _tee.Mark };
        _run = run;
        if (_active != null && _active.Phase == 2 && _active.RunId == 0) _active.RunId = run.Id;
        if (!spec.IsIdle) { Log($"run {run.Id}: build {spec.Build!.Id}  {string.Join(' ', spec.Args.Select(Proc.Quote))}"); _managerMode = false; }

        var (_, enginePe, enginePdb) = LiveCompiler.EngineImage();
        var alc = new RunLoadContext($"bdv-live-run-{run.Id}", enginePe, enginePdb, spec.Build?.Libraries);   // [wyrdmark-kernel] + the build's libraries
        var programPath = _target.IsNone ? Path.Combine(_launchCwd, "BdvEditor") : _target.IsSketch ? _target.Path : Path.Combine(_target.Path, _target.AssemblyName + ".dll");
        var argv = new[] { programPath }.Concat(spec.IsIdle ? new[] { "--nostats" } : spec.Args).ToArray();
        bool mute = O.Mute ?? O.Offscreen;
        var host = new Dictionary<string, object?>
        {
            ["drive"] = (Action<IDictionary<string, object?>>)(ops => Drive(run, ops)),
            ["presenter"] = O.Offscreen ? null : _presenter!.Window,
            // [fontsharp] 0 = follow the visible window (the run renders at the ratio the window shows it at, 1:1: Engine.Live.cs
            // HostedTrackPresenter); --dpr forces one; a headless host renders at 1
            ["dpr"] = O.DprSet ? O.Dpr : O.Offscreen ? 1f : 0f,
            ["mute"] = mute,
            ["overlay"] = (Func<string?>)OverlayText,
            ["args"] = argv,
            ["exit"] = (Action<int>)(code => run.ExitCode ??= code),
            ["viewProxy"] = (Func<IView, Func<Vector2D<int>>, Func<Vector2D<int>>, IView>)ViewProxy.Create,
        };
        if (O.Editor) AddEditorEntries(host, spec);
        if (O.Editor && !O.Offscreen && SharedSurface.Supported)
        {
            host["sharedSurface"] = (Func<(IntPtr, int, int)>)CurrentSurface;
            host["surfaceBound"] = (Action<IntPtr>)(p => run.BoundSurface = p);
        }
        else if (!O.Offscreen && SharedSurface.Supported)
        {
            // [wave 4] a visible live host: a hosted WebGPU run copies its frames into an IOSurface of its own size on the GPU
            // (no readback). GL runs never ask (they keep presenting by readback, as before).
            host["surfaceFor"] = (Func<int, int, IntPtr>)SurfaceFor;
            host["surfaceBound"] = (Action<IntPtr>)(p => run.BoundSurface = p);
        }
        var originalArgs = Environment.GetCommandLineArgs();
        var originalCwd = Directory.GetCurrentDirectory();
        try
        {
            Proc.SetCommandLine(argv);
            Directory.SetCurrentDirectory(_target.WorkingDirectory);
            AppContext.SetData("BdvEngine.Live.Host", host);
            if (spec.IsIdle)
            {
                var idle = alc.Engine.GetType("BdvEngine.Dev.LiveIdle", throwOnError: true)!;
                idle.GetMethod("Run")!.Invoke(null, null);
            }
            else
            {
                var asm = alc.LoadFromStream(new MemoryStream(spec.Build!.Pe!), spec.Build.Pdb != null ? new MemoryStream(spec.Build.Pdb) : null);
                Proc.SetEntryAssembly(asm);
                var entry = asm.EntryPoint ?? throw new InvalidOperationException("the program has no entry point (Main / top-level statements)");
                var ret = entry.Invoke(null, entry.GetParameters().Length == 0 ? null : new object[] { spec.Args });
                if (ret is Task t) t.GetAwaiter().GetResult();
                if (ret is int code) run.ExitCode ??= code;
                else if (ret is Task<int> ti) run.ExitCode ??= ti.Result;
            }
            run.Returned = true;
        }
        catch (Exception e)
        {
            var inner = e is TargetInvocationException { InnerException: { } ie } ? ie : e;
            while (inner is TargetInvocationException { InnerException: { } deeper }) inner = deeper;
            if (inner.GetType().FullName == "BdvEngine.Dev.LiveExitException")
                run.ExitCode ??= (int)(inner.GetType().GetProperty("ExitCode")?.GetValue(inner) ?? 0);
            else run.Crash = inner;
        }
        finally
        {
            AppContext.SetData("BdvEngine.Live.Host", null);
            try { Directory.SetCurrentDirectory(originalCwd); } catch { }
            Proc.SetCommandLine(originalArgs);
            Proc.SetEntryAssembly(_hostEntryAssembly);
            _run = null;
            run.Finished = true;   // [malleus-glue] before failing its evals: Eval re-checks it after submitting
            FailPendingEvals(run);
            alc.Unload();
            Proc.ClearFrameworkCaches();
            _unloaded.Add(new WeakReference(alc));
            _leakDiag.Add((run.Id, new WeakReference(alc)));
            run.Window = null;
            _gcDueTicks = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 2;
            try { _presenter?.MakeCurrent(); } catch { }
        }

        string outcome;
        if (run.Crash != null)
        {
            outcome = $"CRASHED: {run.Crash.GetType().Name}: {run.Crash.Message}";
            _idleText = $"run {run.Id} crashed{(run.Loaded ? $" at frame {run.Frames}" : " during setup")}\n{FormatCrash(run.Crash)}";
            if (!spec.IsIdle) { _crashedWhy = $"run {run.Id} {outcome}"; _crashedIdentity = spec.Identity; }
            Log($"run {run.Id} {outcome}");
            Console.Error.WriteLine(FormatCrash(run.Crash));
        }
        else if (run.ExitCode != null) { outcome = $"exited with code {run.ExitCode}"; _idleText = $"run {run.Id} {outcome}"; }
        else if (!run.Loaded) { outcome = "returned without starting the engine"; _idleText = $"run {run.Id} {outcome}"; }
        else if (run.Closed) { outcome = $"closed itself at frame {run.Frames}"; _idleText = $"run {run.Id} {outcome}"; }
        else outcome = "stopped";
        if (run.Crash == null && !spec.IsIdle && spec.Identity == _crashedIdentity) _crashedIdentity = null;   // (an explicit /run that went fine)
        if (!spec.IsIdle && outcome != "stopped" && run.Crash == null) Log($"run {run.Id} {outcome}");
        if (!spec.IsIdle) _lastEnded = (run.Id, outcome == "stopped" && run.StopReason != null ? $"was restarted ({run.StopReason})" : outcome);

        if (_active != null && _active.RunId == run.Id && !_active.Done.Task.IsCompleted) ResolveEnded(_active, run, outcome);
        if (!spec.IsIdle && outcome != "stopped" && _pendingLaunch == null) _launchIdle = true;
    }

    private static string FormatCrash(Exception e)
    {
        var lines = e.ToString().Split('\n').Select(l => l.TrimEnd())
            .Where(l => !l.Contains("System.Reflection.") && !l.Contains("System.RuntimeMethodHandle")
                        && !l.Contains(" BdvLive.") && !l.Contains("RunHosted"))   // the host's own frames are noise
            .Take(18);
        return string.Join("\n", lines);
    }

    /// <summary>Called by Engine.Run() of the program (via LiveHosting) once the game is loaded; returns
    /// when the run should end.</summary>
    private void Drive(RunState run, IDictionary<string, object?> ops)
    {
        run.Window = ops["window"] as IWindow;
        run.Frame = (Func<double, int>)ops["frame"]!;
        run.Readback = (Func<byte[]?, (byte[], int, int)>)ops["readback"]!;
        run.Stats = (Func<(int, int, int, int, int, int)>)ops["stats"]!;
        if (ops.TryGetValue("capture", out var cap) && cap is ValueTuple<string?, int> c) run.OwnCapture = c;
        if (ops.TryGetValue("editor", out var ed) && ed is Func<string, IDictionary<string, string>, string> rpc) run.EditorRpc = rpc;
        if (ops.TryGetValue("backend", out var bk) && bk is string backend) run.Backend = backend;   // [wave 3]
        if (ops.TryGetValue("publishMs", out var pm) && pm is Func<double> pmf) run.PublishMs = pmf;      // [wave 4]
        if (ops.TryGetValue("console", out var co) && co is Func<string> cof) run.ConsoleJson = cof;           // the run-time console
        // [console] the C# console (docs/native/console.md)
        if (ops.TryGetValue("eval", out var ev) && ev is Func<string, IDictionary<string, string>, Action<string>, int> evf) run.EvalSubmit = evf;
        if (ops.TryGetValue("evalState", out var es) && es is Func<int> esf) run.EvalState = esf;
        if (ops.TryGetValue("evalPump", out var ep) && ep is Action epf) run.EvalPump = epf;
        run.Loaded = true;
        run.LoadMs = run.Clock.Elapsed.TotalMilliseconds;
        if (!run.IsIdle) Log($"run {run.Id} loaded in {run.LoadMs:0} ms");
        var reload = run.IsIdle ? null : _pendingReload is { } pr && pr.Build == run.Spec.Build?.Id ? pr : ((int Build, long ChangeTicks, double BuildMs, double TsMs)?)null;
        if (reload != null) _pendingReload = null;
        bool sized = O.Offscreen || run.IsIdle || O.Editor;
        var last = Stopwatch.GetTimestamp();
        while (true)
        {
            Tick(inDrive: true);
            if (_quit || run.StopRequested || run.Ended) break;
            if (reload is { } rl && run.Frames >= 1)
            {
                // save → the new page's first frame: the hot-reload time a user sees (build + load + boot + one frame)
                reload = null;
                var j = new JsonObject
                {
                    ["build"] = rl.Build, ["run"] = run.Id, ["saveToFrameMs"] = Math.Round(Stopwatch.GetElapsedTime(rl.ChangeTicks).TotalMilliseconds),
                    ["buildMs"] = Math.Round(rl.BuildMs), ["tsnetMs"] = Math.Round(rl.TsMs), ["roslynMs"] = Math.Round(rl.BuildMs - rl.TsMs),
                    ["loadMs"] = Math.Round(run.LoadMs), ["web"] = _web?.LastTimes?.DeepClone(),
                };
                _reload.Add(j);
                if (_reload.Count > 10) _reload.RemoveAt(0);
                Log($"reload: save → first frame {j["saveToFrameMs"]} ms (build {j["buildMs"]} ms: tsnet {j["tsnetMs"]}, Roslyn {j["roslynMs"]}; load {j["loadMs"]} ms)");
            }
            int evalState = run.EvalState?.Invoke() ?? 0;   // [console] an eval pending in this run
            if (evalState != 0) run.EvalPump!();
            if (O.Editor && O.Offscreen)
            {
                // headless editor: the game keeps running (~30 fps) so play / edits / screenshots behave like the window
                double dt = Math.Min(0.1, Stopwatch.GetElapsedTime(last).TotalSeconds);
                if (dt >= 1.0 / 30)
                {
                    last = Stopwatch.GetTimestamp();
                    StepFrame(run, dt);
                }
                else _signal.WaitOne(evalState != 0 ? 1 : 5);
            }
            else if (!O.Offscreen)
            {
                double dt = Math.Min(0.1, Stopwatch.GetElapsedTime(last).TotalSeconds);
                last = Stopwatch.GetTimestamp();
                StepFrame(run, dt);
                if (!sized)
                {
                    // Give the window the run's size (the OS clamps it to the screen; the picture is letterboxed then).
                    sized = true;
                    var (_, _, w, h, _, _) = run.Stats!();
                    if (w > 0 && h > 0 && _presenter!.Window.Size != new Vector2D<int>(w, h)) _presenter.Window.Size = new Vector2D<int>(w, h);
                }
                if (!run.Ended) Present(run);
            }
            else if (evalState == 2)
            {
                // [console] headless, an eval waits for frames / game time (Frames, Seconds, Until, Shot): step them now, at the
                // fixed step shots use, as fast as the game renders
                StepFrame(run, EvalDt);
                last = Stopwatch.GetTimestamp();
            }
            else if (evalState == 3)
            {
                // [console] headless, an eval runs and waits for something else (Task.Delay, I/O): the game runs in real time
                if (Stopwatch.GetElapsedTime(last).TotalSeconds >= 1.0 / 60) { StepFrame(run, EvalDt); last = Stopwatch.GetTimestamp(); }
                else _signal.WaitOne(1);
            }
            else if (evalState == 1) _signal.WaitOne(1);   // compiling: pump again shortly
            else _signal.WaitOne(15);   // headless: paused between requests
            Housekeeping();
        }
    }

    private void StepFrame(RunState run, double dt)
    {
        long t0 = Stopwatch.GetTimestamp();
        double c0 = BdvEngine.ThreadCpu.Seconds();
        int code = run.Frame!(Math.Max(dt, 1e-6));   // ImGui aborts the process on a zero time step
        run.Frames++;
        run.LastFrameMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        _frameMs = _frameMs * 0.9 + run.LastFrameMs * 0.1;   // [wave 4] /status frameMs, frameCpuMs (main thread)
        _frameCpuMs = _frameCpuMs * 0.9 + (BdvEngine.ThreadCpu.Seconds() - c0) * 1000 * 0.1;
        if (code == 1) run.Closed = true;
    }

    private double _frameMs, _frameCpuMs, _presentCpuMs;

    private int _lastW, _lastH;
    private double _presentMs, _readMs;

    private void Present(RunState run)
    {
        if (O.Offscreen || _presenter == null) return;
        double c0 = BdvEngine.ThreadCpu.Seconds();
        try { PresentCore(run); }
        finally { _presentCpuMs = _presentCpuMs * 0.9 + (BdvEngine.ThreadCpu.Seconds() - c0) * 1000 * 0.1; }
    }

    private void PresentCore(RunState run)
    {
        long t0 = Stopwatch.GetTimestamp();
        if (run.BoundSurface != IntPtr.Zero && run.BoundSurface == _surface)
        {
            // zero copy: the run rendered straight into the shared IOSurface (it flushed at the end of its frame)
            if (_presenter.ShowSurface(_surface, _surfW, _surfH))
            {
                _lastWasSurface = true;
                run.Window?.GLContext?.MakeCurrent();
                _presentMs = _presentMs * 0.9 + Stopwatch.GetElapsedTime(t0).TotalMilliseconds * 0.1;
                _readMs *= 0.9;
                return;
            }
            run.BoundSurface = IntPtr.Zero;
            _surfaceFailed = true;
        }
        _lastWasSurface = false;
        var (buf, w, h) = run.Readback!(_readBuf);
        long t1 = Stopwatch.GetTimestamp();
        _readBuf = buf;
        _lastW = w; _lastH = h;
        _presenter.Show(buf, w, h);
        run.Window?.GLContext?.MakeCurrent();
        _presentMs = _presentMs * 0.9 + Stopwatch.GetElapsedTime(t0).TotalMilliseconds * 0.1;
        _readMs = _readMs * 0.9 + Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds * 0.1;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  commands
    // ═════════════════════════════════════════════════════════════════════

    private void Advance(Command c, bool inDrive)
    {
        switch (c)
        {
            case StopCommand:
                Respond(c, new JsonObject { ["ok"] = true, ["stopping"] = true });
                _quit = true;
                return;
            case ShotCommand s: AdvanceShot(s, inDrive); return;
            case RunCommand r: AdvanceRun(r, inDrive); return;
            case EditorCommand e: AdvanceEditor(e, inDrive); return;
        }
    }

    /// <summary>Phase 0 → make sure the build reflects the files on disk right now; 1 → wait for it.</summary>
    private bool AwaitFreshBuild(Command c)
    {
        if (c.Phase == 0) { PollNow(); MaybeCompile(force: true); c.Phase = 1; }
        if (!BuildCurrent) { MaybeCompile(force: true); return false; }
        return true;
    }

    private void AdvanceShot(ShotCommand s, bool inDrive)
    {
        if (_target.IsNone) { Respond(s, ShotJson(s, null, ok: false, error: "no project open (Project Manager): /run?target=<project> first")); return; }
        // --keep: continue the running program as it is (no build wait, no restart); when it can't, the shot goes on below
        // exactly like one without --keep (a fresh start) and says why in keepNote
        if (s.Keep && s.Phase == 0 && TryKeep(s)) s.Phase = 3;
        if (s.Phase <= 1)
        {
            if (!AwaitFreshBuild(s)) return;
            if (_good == null) { Respond(s, ShotJson(s, null, ok: false, error: "no successful build yet")); return; }
            var args = (s.Args ?? _args).ToList();
            Remove(args, "--shot"); args.Add("--shot"); args.Add(s.Out);
            if (s.Size != null) { Remove(args, "--size"); args.Add("--size"); args.Add(s.Size); }
            if (s.Frames != null) { Remove(args, "--frames"); args.Add("--frames"); args.Add(s.Frames.Value.ToString()); }
            int ai = args.IndexOf("--frames");
            s.N = s.Frames ?? (ai >= 0 && ai + 1 < args.Count && int.TryParse(args[ai + 1], out var af) ? af : 30);
            _args = args.ToArray();
            var spec = Spec(_good);
            var run = _run;
            // reuse a program that is "frame <= N after start" of this exact build + args (not one --keep shots have stepped)
            if (!s.Keep && run != null && run.Loaded && !run.IsIdle && !run.Ended && !run.StopRequested && !run.Kept
                && run.Spec.Identity == spec.Identity && run.Frames <= s.N)
            {
                s.RunId = run.Id;
                s.Phase = 3;
            }
            else
            {
                s.Restarted = true;
                s.Phase = 2;
                s.RunId = 0;
                _pendingLaunch = spec;
                if (run != null) { run.StopRequested = true; run.StopReason ??= s.Keep ? "a --keep shot could not continue it" : "a shot without --keep"; }
                return;
            }
        }
        if (!inDrive || _run == null || _run.Id != s.RunId || !_run.Loaded) return;
        StepAndCapture(s, _run);
    }

    /// <summary>A --keep shot: continue the running program — N more frames from where it is, no restart, no build wait —
    /// when it can: a program is running, with the same program args (no args given = the running program's) and size.
    /// Otherwise it returns false with the reason in <see cref="ShotCommand.KeepNote"/>, and the shot starts the program fresh
    /// like a shot without --keep (a running program can't take new arguments: they are read at its start). Also says when
    /// the program it continues is not the one the last shot showed (restarted in between) or runs older code than on disk.</summary>
    private bool TryKeep(ShotCommand s)
    {
        PollNow();
        var run = _run;
        string? why = null;
        if (run == null || run.IsIdle || !run.Loaded || run.Ended)
            why = "no program is running" + (_lastEnded.Id != 0 ? $" (run {_lastEnded.Id} {_lastEnded.What})" : "");
        else if (run.StopRequested) why = $"run {run.Id} is being restarted ({run.StopReason ?? "a new build"})";
        else if (s.Args != null && AppArgsKey(s.Args) != AppArgsKey(run.Spec.Args))
            why = $"the app args differ from the running program's (running: {ShowArgs(run.Spec.Args)}; asked: {ShowArgs(s.Args)}) — " +
                  "a running program can't take new arguments; leave them out (no `--`) to continue it";
        else if ((s.Size ?? ArgValue(s.Args, "--size")) is { } want && RunSize(run) is { } have && want != have)
            why = $"it renders at {have}, the shot asked for --size {want}";
        if (why != null)
        {
            s.KeepNote = $"not continued: {why} — this shot starts the program fresh";
            Log("--keep " + s.KeepNote);
            return false;
        }
        run = run!;
        s.RunId = run.Id;
        s.N = s.Frames ?? IntArg(s.Args, "--frames") ?? 30;
        var notes = new List<string>();
        if (_lastServedRun != 0 && run.Id != _lastServedRun)
            notes.Add($"not continued: run {_lastServedRun} (the program the last shot showed) " +
                      $"{(_lastEnded.Id == _lastServedRun ? _lastEnded.What : "has ended")}; this shot steps run {run.Id} from its frame {run.Frames}");
        else s.Kept = true;
        var built = run.Spec.Build!;
        if (_good != null && _good.Id != built.Id) notes.Add($"it still runs build {built.Id}: build {_good.Id} has newer code (a shot without --keep restarts on it)");
        else if (_compiling != null || !BuildCurrent) notes.Add($"it still runs build {built.Id}: files changed since (compiling)");
        if (run.Spec.DataStamp != 0 && run.Spec.DataStamp != _dataStampSeen) notes.Add("project data (*.json) changed since it started: it still has the old data");
        if (notes.Count > 0) s.KeepNote = string.Join("; ", notes);
        Log($"--keep: run {run.Id} from frame {run.Frames}{(s.KeepNote != null ? " — " + s.KeepNote : "")}");
        return true;
    }

    /// <summary>The program's own arguments: without the capture flags a shot sets (--shot, --frames, --size).</summary>
    private static List<string> AppArgs(IEnumerable<string> args)
    {
        var l = args.ToList();
        Remove(l, "--shot"); Remove(l, "--frames"); Remove(l, "--size");
        return l;
    }
    private static string AppArgsKey(IEnumerable<string> args) => string.Join('\u001f', AppArgs(args));
    private static string ShowArgs(IEnumerable<string> args) { var l = AppArgs(args); return l.Count == 0 ? "none" : string.Join(' ', l.Select(Proc.Quote)); }
    private static string? ArgValue(IReadOnlyList<string>? args, string flag)
    {
        if (args == null) return null;
        for (int i = args.Count - 2; i >= 0; i--) if (args[i] == flag) return args[i + 1];
        return null;
    }
    private static int? IntArg(IReadOnlyList<string>? args, string flag) => int.TryParse(ArgValue(args, flag), out var v) ? v : null;

    /// <summary>The size the run renders at (its viewport; else its --size argument).</summary>
    private static string? RunSize(RunState run)
    {
        try { if (run.Stats != null) { var st = run.Stats(); if (st.Item3 > 0 && st.Item4 > 0) return $"{st.Item3}x{st.Item4}"; } } catch { }
        return ArgValue(run.Spec.Args, "--size");
    }

    private static void Remove(List<string> args, string flag)
    {
        for (int i = args.IndexOf(flag); i >= 0; i = args.IndexOf(flag))
            args.RemoveRange(i, Math.Min(2, args.Count - i));
    }

    private void StepAndCapture(ShotCommand s, RunState run)
    {
        int target = s.Keep ? run.Frames + s.N : s.N;
        var sw = Stopwatch.StartNew();
        int stepped = 0;
        long lastPump = Stopwatch.GetTimestamp();
        long real = Stopwatch.GetTimestamp();
        while (run.Frames < target && !run.Closed)
        {
            double dt = s.Dt > 0 ? s.Dt : Math.Min(0.1, Stopwatch.GetElapsedTime(real).TotalSeconds);
            real = Stopwatch.GetTimestamp();
            StepFrame(run, dt);
            stepped++;
            if (Stopwatch.GetElapsedTime(lastPump).TotalMilliseconds > 250) { PumpEvents(); lastPump = Stopwatch.GetTimestamp(); }
        }
        var stale = _last != null && !_last.Success;
        // A compile error arrived while the last good build sat on its captured frame: redraw that frame
        // (zero time step) so the picture carries the error overlay and can't be mistaken for the new code.
        if (stale && stepped == 0 && !run.Closed) { StepFrame(run, 1e-6); if (!run.Closed) StepFrame(run, 1e-6); }   // ImGui shows a new window on its 2nd frame
        double stepMs = sw.Elapsed.TotalMilliseconds;
        var cap = Stopwatch.StartNew();
        string? error = null;
        int w = 0, h = 0;
        try
        {
            var (buf, bw, bh) = run.Readback!(_readBuf);
            _readBuf = buf; w = bw; h = bh;
            if (w == 0) error = "nothing rendered yet";
            else Png.SaveBottomUpRgba(s.Out, buf, w, h);
        }
        catch (Exception e) { error = $"capture failed: {e.Message}"; }
        double capMs = cap.Elapsed.TotalMilliseconds;
        var j = ShotJson(s, run, ok: error == null && !stale, error: error ?? (stale ? "compile errors — this picture is the last good build" : null));
        j["path"] = error == null ? s.Out : null;
        j["width"] = w; j["height"] = h;
        j["frame"] = run.Frames;
        j["stepped"] = stepped;
        j["stepMs"] = Math.Round(stepMs, 1);
        j["frameMs"] = stepped > 0 ? Math.Round(stepMs / stepped, 2) : 0;
        j["captureMs"] = Math.Round(capMs, 1);
        if (run.Closed) j["note"] = $"the program closed itself at frame {run.Frames}";
        if (s.Keep) run.Kept = true;
        _lastServedRun = run.Id;
        Respond(s, j);
        Log($"shot {(error != null ? "FAILED" : stale ? "STALE (compile errors)" : "ok")} {s.Out}  frame {run.Frames} ({stepped} stepped, {stepMs:0} ms, capture {capMs:0} ms)  total {s.Clock.Elapsed.TotalMilliseconds:0} ms");
        if (!O.Offscreen && w > 0 && _readBuf != null) { _presenter!.Show(_readBuf, w, h); run.Window?.GLContext?.MakeCurrent(); }
    }

    private JsonObject ShotJson(Command c, RunState? run, bool ok, string? error)
    {
        var j = new JsonObject { ["ok"] = ok };
        if (error != null) j["error"] = error;
        var builtDuring = _last != null && _last.Id > c.BuildBefore ? _last : null;
        j["build"] = _good?.Id;
        j["compileMs"] = builtDuring != null ? Math.Round(builtDuring.Ms, 0) : 0;
        j["restarted"] = c.Restarted;
        if (c is ShotCommand { Keep: true } ks) { j["kept"] = ks.Kept; if (ks.KeepNote != null) j["keepNote"] = ks.KeepNote; }
        if (_last != null && !_last.Success) { j["stale"] = _good != null; j["errors"] = ToArray(_last.Errors.Take(40)); }
        if (run != null)
        {
            j["run"] = run.Id;
            j["backend"] = run.Backend;   // [wave 4] the backend the run really used (an automatic start may fall back to GL)
            j["loadMs"] = c.Restarted ? Math.Round(run.LoadMs, 0) : 0;
            if (run.Stats != null && run.Loaded && !run.Ended)
            {
                try { var st = run.Stats(); j["drawCalls"] = st.Item1; j["viewport"] = $"{st.Item3}x{st.Item4}"; } catch { }
            }
            j["console"] = ToArray(_tee.Since(run.ConsoleMark, 40));
        }
        j["totalMs"] = Math.Round(c.Clock.Elapsed.TotalMilliseconds, 0);
        return j;
    }

    private void AdvanceRun(RunCommand r, bool inDrive)
    {
        if (r.Phase == 0)
        {
            if (r.Target is "" or "none")
            {
                if (!O.Editor) { Respond(r, new JsonObject { ["ok"] = false, ["error"] = "target= is required (only an editor host can close its project)" }); return; }
                CloseProject();
                Respond(r, new JsonObject { ["ok"] = true, ["closed"] = true, ["manager"] = true });
                return;
            }
            if (r.Target != null)
            {
                try
                {
                    var t = Target.Resolve(r.Target, _launchCwd);
                    if (t.Path != _target.Path)
                    {
                        Log($"switching target to {t.Kind} {t.Path}");
                        SetTarget(t);
                        if (r.Args == null) _args = O.Offscreen && !O.Editor ? DefaultArgs(t).Concat(new[] { "--shot", PlaceholderShot() }).ToArray() : DefaultArgs(t);
                        // editor host: the Project Manager shows while the next project compiles (and its errors, if it fails)
                        if (O.Editor) ShowManager();
                    }
                }
                catch (Exception e) { Respond(r, new JsonObject { ["ok"] = false, ["error"] = e.Message }); return; }
            }
            else if (_target.IsNone) { Respond(r, new JsonObject { ["ok"] = false, ["error"] = "no project open: pass target=<project folder | sketch.cs>" }); return; }
            if (r.Args != null) _args = O.Offscreen && !O.Editor && !HasShot(r.Args) && r.Wait != "exit" ? r.Args.Concat(new[] { "--shot", PlaceholderShot() }).ToArray() : r.Args;
        }
        if (r.Phase <= 1)
        {
            if (!AwaitFreshBuild(r)) return;
            if (_good == null || (_last != null && !_last.Success && r.Target != null))
            {
                var j = new JsonObject { ["ok"] = false, ["error"] = "build failed", ["errors"] = ToArray(_last?.Errors.Take(40) ?? Enumerable.Empty<string>()) };
                Respond(r, j);
                return;
            }
            r.Phase = 2; r.RunId = 0; r.Restarted = true;
            _pendingLaunch = Spec(_good);
            if (_run != null) { _run.StopRequested = true; _run.StopReason ??= "/run started the program again"; }
            return;
        }
        if (!inDrive || _run == null || _run.Id != r.RunId || !_run.Loaded) return;
        var run = _run;
        if (r.Wait == "exit")
        {
            long lastPump = Stopwatch.GetTimestamp();
            while (!run.Ended && run.Frames < r.MaxFrames && !_quit)
            {
                StepFrame(run, r.Dt);
                if (run.OwnCapture.Path != null && run.Frames >= run.OwnCapture.Frame)
                {
                    var (buf, w, h) = run.Readback!(_readBuf); _readBuf = buf;
                    if (w > 0) { Png.SaveBottomUpRgba(run.OwnCapture.Path, buf, w, h); Console.WriteLine($"[capture] saved {run.OwnCapture.Path} ({w}x{h})"); }
                    run.Closed = true;
                }
                if (Stopwatch.GetElapsedTime(lastPump).TotalMilliseconds > 250) { PumpEvents(); lastPump = Stopwatch.GetTimestamp(); }
            }
            if (!run.Ended) { var j = RunJson(r, run); j["note"] = $"still running after {run.Frames} frames"; Respond(r, j); }
            // ended: resolved by Launch when the run unwinds
            return;
        }
        _lastServedRun = run.Id;   // a --keep shot after /run continues this program
        Respond(r, RunJson(r, run));
    }

    private JsonObject RunJson(Command c, RunState run)
    {
        var j = ShotJson(c, run, ok: run.Crash == null, error: null);
        j["frames"] = run.Frames;
        if (run.ExitCode != null) j["exitCode"] = run.ExitCode;
        return j;
    }

    private void ResolveEnded(Command c, RunState run, string outcome)
    {
        var j = ShotJson(c, run, ok: run.Crash == null && c is RunCommand && (run.ExitCode ?? 0) == 0, error: null);
        j["outcome"] = outcome;
        j["frames"] = run.Frames;
        if (run.ExitCode != null) j["exitCode"] = run.ExitCode;
        if (run.Crash != null) { j["error"] = "the program crashed"; j["crash"] = FormatCrash(run.Crash); }
        else if (c is ShotCommand) j["error"] = $"the program ended before frame {((ShotCommand)c).N}: {outcome}";
        Respond(c, j);
    }

    private void Respond(Command c, JsonObject j)
    {
        c.Done.TrySetResult(j.ToJsonString());
        if (ReferenceEquals(_active, c)) _active = null;
    }

    private static JsonArray ToArray(IEnumerable<string> items)
    {
        var a = new JsonArray();
        foreach (var s in items) a.Add(s);
        return a;
    }

    // ═════════════════════════════════════════════════════════════════════
    //  status (read from HTTP threads — snapshot fields only)
    // ═════════════════════════════════════════════════════════════════════

    public string StatusJson()
    {
        var run = _run;
        var last = _last;
        var j = new JsonObject
        {
            ["ok"] = true,
            ["pid"] = Environment.ProcessId,
            ["port"] = O.Port,
            ["target"] = _target.Path,
            ["kind"] = _target.Kind,
            ["cwd"] = _target.WorkingDirectory,
            ["args"] = ToArray(_args),
            ["offscreen"] = O.Offscreen,
            ["editor"] = O.Editor,
            ["manager"] = O.Editor && _managerMode,
            ["presentMs"] = Math.Round(_presentMs, 2), ["readbackMs"] = Math.Round(_readMs, 2),
            // [wave 4] main-thread cost per frame (moving averages): the run's frame (wall / thread CPU), presenting (thread CPU),
            // and how the frame reached the window ("surface" = the shared IOSurface, "readback" otherwise)
            ["frameMs"] = Math.Round(_frameMs, 2), ["frameCpuMs"] = Math.Round(_frameCpuMs, 2), ["presentCpuMs"] = Math.Round(_presentCpuMs, 2),
            ["presentPath"] = O.Offscreen ? "none" : _lastWasSurface ? "surface" : "readback",
            ["publishMs"] = run?.PublishMs != null ? Math.Round(run.PublishMs(), 3) : 0,
            ["uploadMs"] = Math.Round(_presenter?.UploadMs ?? 0, 2), ["swapMs"] = Math.Round(_presenter?.SwapMs ?? 0, 2),
            ["state"] = _compiling != null ? "compiling" : run == null ? "idle" : run.IsIdle ? "idle" : run.Loaded ? "running" : "loading",
            ["goodBuild"] = _good?.Id,
            ["uptimeS"] = Math.Round(_uptime.Elapsed.TotalSeconds, 1),
            ["runs"] = _runSeq,
            ["contextsAwaitingUnload"] = _unloaded.Count(w => w.IsAlive),
            ["memoryMB"] = Environment.WorkingSet >> 20,
            ["footprintMB"] = HostGuard.FootprintMb(),   // [wyrdmark-kernel] resident + compressed + swapped
            ["argsHook"] = _argsHookWorks,
        };
        if (last != null)
            j["build"] = new JsonObject
            {
                ["id"] = last.Id, ["ok"] = last.Success, ["ms"] = Math.Round(last.Ms), ["files"] = last.Files, ["reparsed"] = last.Reparsed,
                ["warnings"] = last.Warnings, ["errors"] = ToArray(last.Errors.Take(40)),
                // web projects: where the time of a save went (tsnet and its phases, Roslyn), and save → page up
                ["web"] = _web?.LastTimes?.DeepClone(),
            };
        if (_reload.Count > 0) j["reloads"] = new JsonArray(_reload.Select(x => (JsonNode)x.DeepClone()).ToArray());
        if (run != null)
            j["run"] = new JsonObject
            {
                ["id"] = run.Id, ["idle"] = run.IsIdle, ["loaded"] = run.Loaded, ["frames"] = run.Frames, ["backend"] = run.Backend, ["kept"] = run.Kept,
                ["loadMs"] = Math.Round(run.LoadMs), ["lastFrameMs"] = Math.Round(run.LastFrameMs, 2),
            };
        if (run?.ConsoleJson != null)
        {
            // the run's run-time console (docs/TSNET.md §12): graceful engine-gap sites hit, uncaught errors, console.error / warn
            try { j["console"] = JsonNode.Parse(run.ConsoleJson()); } catch (Exception e) { j["console"] = new JsonObject { ["error"] = e.Message }; }
        }
        if (_target.Notes.Count > 0) j["notes"] = ToArray(_target.Notes);
        return j.ToJsonString();
    }

    public string ErrorsJson()
    {
        var last = _last;
        return new JsonObject { ["ok"] = last?.Success ?? false, ["errors"] = ToArray(last?.Errors ?? new List<string>()) }.ToJsonString();
    }

    public List<string> LogTail(int n) => _tee.Tail(n);

    /// <summary>Save what the visible window shows on its next present (debugging the presenter).</summary>
    public string CaptureWindow(string path)
    {
        if (_presenter == null || O.Offscreen) return new JsonObject { ["ok"] = false, ["error"] = "no visible window (offscreen host)" }.ToJsonString();
        int before = _presenter.CapturesDone;
        _presenter.CapturePath = path;
        for (int i = 0; i < 150 && _presenter.CapturesDone == before; i++) Thread.Sleep(20);
        var ok = _presenter.CapturesDone != before && File.Exists(path);
        var size = _presenter.Window.Size; var fb = _presenter.Window.FramebufferSize;
        return new JsonObject { ["ok"] = ok, ["path"] = path, ["window"] = $"{size.X}x{size.Y}", ["framebuffer"] = $"{fb.X}x{fb.Y}" }.ToJsonString();
    }

    private void Log(string s) => Console.WriteLine($"[live] {s}");

    // ═════════════════════════════════════════════════════════════════════
    //  the C# console (docs/native/console.md): /eval /input /time /complete /dbg
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The fixed step a headless host advances while an eval waits for frames (the shots' default).</summary>
    private const double EvalDt = 1.0 / 60.0;

    /// <summary>Run a console request in the current program (HTTP thread): waits up to <paramref name="waitRunS"/> for a
    /// program to be running (a build in progress, a restart), submits it to the run's main thread and returns the reply JSON,
    /// with the console lines printed meanwhile. A reply that does not come <paramref name="graceS"/> after the eval's own
    /// timeout means the main thread is stuck (a runaway snippet calling into code that loops): said so, the host stays up.</summary>
    public async Task<string> Eval(string kind, string code, Dictionary<string, string> opts, double waitRunS = 120, double graceS = 10)
    {
        var clock = Stopwatch.StartNew();
        RunState? run = null;
        while (clock.Elapsed.TotalSeconds < waitRunS)
        {
            run = _run;
            if (run is { Loaded: true, Ended: false, StopRequested: false, IsIdle: false }) break;
            if (_compiling == null && _last != null && !_last.Success && _good == null)
                return new JsonObject { ["ok"] = false, ["error"] = "build", ["message"] = "the program does not compile", ["errors"] = ToArray(_last.Errors.Take(40)) }.ToJsonString();
            if (_target.IsNone) return new JsonObject { ["ok"] = false, ["error"] = "no-program", ["message"] = "no project open (Project Manager): /run?target=<project> first" }.ToJsonString();
            if (run is { Loaded: true, IsIdle: true } && _pendingLaunch == null && _compiling == null && !O.Offscreen)
                return new JsonObject { ["ok"] = false, ["error"] = "no-program", ["message"] = "no program is running: " + (_idleText ?? "idle") }.ToJsonString();
            if (run == null && O.Offscreen && !O.Editor && _pendingLaunch == null && _compiling == null && _good is { } good && _active == null)
            {
                // [wyrdmark-kernel] …unless that very program crashed: say so instead of crashing it again on every eval
                if (_crashedIdentity is { } crashed && Spec(good).Identity == crashed)
                    return new JsonObject { ["ok"] = false, ["error"] = "crashed", ["message"] = $"no program is running: {_crashedWhy} — not started again for an eval (save a fix, or /run)" }.ToJsonString();
                Enqueue(new RunCommand { Wait = "load" });   // a headless host with nothing running: start the program
            }
            run = null;
            await Task.Delay(20);
        }
        if (run == null) return new JsonObject { ["ok"] = false, ["error"] = "no-program", ["message"] = $"no program running after {waitRunS:0} s" }.ToJsonString();
        if (run.EvalSubmit == null) return new JsonObject { ["ok"] = false, ["error"] = "unavailable", ["message"] = "this program's engine has no C# console (rebuild it against the current engine)" }.ToJsonString();
        opts["kind"] = kind;
        double timeout = double.TryParse(opts.GetValueOrDefault("timeout"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) && t > 0 ? t : 30;
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        long mark = _tee.Mark;
        int id = run.EvalSubmit(code, opts, json => tcs.TrySetResult(json));
        run.PendingEvals[id] = tcs;
        // [malleus-glue] the run was torn down between the check above and the submit (a reload): its main thread will never
        // pump this eval, and FailPendingEvals may already have run — answer now instead of after timeout + grace (REQUESTS #50)
        if (run.Finished && run.PendingEvals.TryRemove(id, out _))
            tcs.TrySetResult(new JsonObject { ["ok"] = false, ["error"] = "run-ended", ["id"] = id, ["message"] = $"run {run.Id} ended as the eval arrived ({run.StopReason ?? "stopped"}): send it again" }.ToJsonString());
        _signal.Set();   // a headless host waiting between requests: pump now
        // [malleus-glue] WaitAsync, not WhenAny(reply, Task.Delay(timeout)): the delay's timer outlived the reply by the whole
        // timeout, and its continuation chain held this method's state — `run`, whose delegates pin the run's load context — so
        // every run that answered an eval stayed loaded after a reload until that timer fired (#51; 30–500 s per eval)
        bool answered;
        try { await tcs.Task.WaitAsync(TimeSpan.FromSeconds(timeout + graceS)); answered = true; }
        catch (TimeoutException) { answered = false; }
        run.PendingEvals.TryRemove(id, out _);
        string reply;
        if (!answered)
        {
            var stuck = run.Ended ? "the program ended" : $"the main thread is still busy (frame {run.Frames}; last frame {run.LastFrameMs:0} ms) — " +
                "a runaway snippet calling code that does not return? The host stays up; the program's thread cannot be interrupted";
            return new JsonObject { ["ok"] = false, ["error"] = "runaway", ["id"] = id, ["message"] = $"no reply {timeout + graceS:0} s after the eval started: {stuck}" }.ToJsonString();
        }
        reply = tcs.Task.Result;
        try
        {
            var j = JsonNode.Parse(reply)!.AsObject();
            j["run"] = run.Id;
            j["build"] = run.Spec.Build?.Id;
            j["backend"] = run.Backend;
            var lines = _tee.Since(mark, 60).Where(l => !l.StartsWith("[live]", StringComparison.Ordinal)).ToList();
            if (lines.Count > 0) j["console"] = ToArray(lines);
            j["roundTripMs"] = Math.Round(clock.Elapsed.TotalMilliseconds, 2);
            return j.ToJsonString(RelaxedJson);
        }
        catch { return reply; }
    }

    /// <summary>Replies keep '&lt;', quotes and non-ASCII readable (agents read the raw JSON).</summary>
    private static readonly System.Text.Json.JsonSerializerOptions RelaxedJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static void FailPendingEvals(RunState run)
    {
        foreach (var (id, tcs) in run.PendingEvals)
            tcs.TrySetResult(new JsonObject
            {
                ["ok"] = false, ["error"] = "run-ended", ["id"] = id,
                ["message"] = $"run {run.Id} ended before the eval finished ({(run.Crash != null ? "crashed: " + run.Crash.Message : run.StopReason ?? (run.ExitCode != null ? $"exit code {run.ExitCode}" : "stopped"))})",
            }.ToJsonString());
        run.PendingEvals.Clear();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  editor host (tools/bdv-editor) — see BdvEngine/Editor/EditorHostLink.cs for the contract
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Editor state that survives reloads (selection, camera, layout): owned by the host, BCL types only.</summary>
    private readonly Dictionary<string, string> _editorStore = new();

    private void AddEditorEntries(Dictionary<string, object?> host, RunSpec spec)
    {
        host["editor"] = true;
        host["editorStore"] = _editorStore;
        host["editorSize"] = (Func<(int, int, float)>)EditorWindowSize;
        host["buildInfo"] = (Func<string>)BuildInfoJson;
        host["consoleSince"] = (Func<long, int, (long, string[])>)ConsoleSince;
        host["rebuild"] = (Action)ForceRebuild;
        host["presentMs"] = (Func<double>)(() => _presentMs);
        host["openProject"] = (Action<string, string>)((target, args) =>
            Enqueue(new RunCommand { Target = target, Args = Proc.SplitArgs(args), Wait = "load" }));
        host["closeProject"] = (Action)(() => Enqueue(new RunCommand { Target = "", Wait = "load" }));
        // the host's target right now ("" = none): the Project Manager shows "opening X" / X's build errors from it
        host["currentTarget"] = (Func<string>)(() => _target.Path);
        // [editor-save] the project's exact compile settings and files, for the editor's code service (completion, live errors)
        host["compileInfo"] = (Func<string>)CompileInfoJson;
        host["target"] = spec.Manager
            ? new JsonObject { ["kind"] = "none", ["path"] = "", ["launchDir"] = _launchCwd }.ToJsonString()
            : new JsonObject
            {
                ["kind"] = _target.Kind, ["path"] = _target.Path,
                ["dir"] = _target.IsSketch ? Path.GetDirectoryName(_target.Path) : _target.Path,
                ["assembly"] = _target.IsSketch ? Path.GetFileNameWithoutExtension(_target.Path) : _target.AssemblyName,
                ["gameDir"] = _target.WebGameDir,
            }.ToJsonString();
    }

    /// <summary>[editor-save] What the editor's Roslyn service needs to see the project as this host compiles it: the C# files,
    /// the csproj's <c>&lt;Compile Remove&gt;</c> patterns, nullable, warnings off, defines, language version, unsafe, the
    /// global usings text (implicit + <c>&lt;Using&gt;</c> items).</summary>
    private string CompileInfoJson()
    {
        var t = _target;
        if (t.IsNone) return "{}";
        var s = t.Settings;
        return new JsonObject
        {
            ["kind"] = t.Kind,
            ["files"] = new JsonArray(t.SourceFiles().Select(f => (JsonNode)f).ToArray()),
            ["removes"] = new JsonArray(s.Removes.Select(r => (JsonNode)r.ToString()).ToArray()),
            ["nullable"] = s.Nullable,
            ["noWarn"] = new JsonArray(s.NoWarn.Select(w => (JsonNode)w).ToArray()),
            ["defines"] = new JsonArray(s.Defines.Select(d => (JsonNode)d).ToArray()),
            ["langVersion"] = s.LangVersion,
            ["allowUnsafe"] = s.AllowUnsafe,
            ["outputExe"] = s.OutputExe,
            ["usings"] = s.GlobalUsingsText(),
            ["assembly"] = s.AssemblyName ?? t.AssemblyName,
        }.ToJsonString();
    }

    /// <summary>Make <paramref name="t"/> the target: a fresh compiler and file watch (nothing built yet).</summary>
    private void SetTarget(Target t)
    {
        if (_compiling != null) { try { _compiling.Wait(); } catch { } _compiling = null; }
        _target = t;
        _compiler = new LiveCompiler(t, O.Optimize);
        _ts = null;
        _web = null;
        _builtSnap = null; _good = null; _last = null;
        lock (_watchLock) { _seen = TakeSnapshot(); _dataStampSeen = _seen.Data; }
        Registry.Write(O.Port, TargetPath, TargetKind, O.Offscreen);
        UpdateTitle();
    }

    /// <summary>Editor host: replace the running program with the Project Manager (unless it already shows).</summary>
    private void ShowManager()
    {
        _managerMode = true;
        if (_run is { IsIdle: true, Spec.Manager: true } && !_run.StopRequested) return;
        _pendingLaunch = new RunSpec { Manager = true };
        if (_run != null) _run.StopRequested = true;
    }

    /// <summary>Editor host: close the project — no target, the Project Manager shows.</summary>
    private void CloseProject()
    {
        if (_target.IsNone && _managerMode) { ShowManager(); return; }
        Log("project closed: Project Manager");
        SetTarget(Target.None(_launchCwd));
        _args = Array.Empty<string>();
        ShowManager();
    }

    // ── shared IOSurface (macOS): the run renders the editor window straight into it ──
    private IntPtr _surface;
    private int _surfW, _surfH;
    private bool _lastWasSurface, _surfaceFailed;
    private readonly List<(IntPtr Surface, long Due)> _retiredSurfaces = new();

    private (IntPtr, int, int) CurrentSurface()
    {
        if (_surfaceFailed) return (IntPtr.Zero, 0, 0);
        var (w, h, dpr) = EditorWindowSize();
        int fw = Math.Max(1, (int)MathF.Round(Math.Max(64, w) * dpr)), fh = Math.Max(1, (int)MathF.Round(Math.Max(64, h) * dpr));
        return (SurfaceFor(fw, fh), _surfW, _surfH);
    }

    /// <summary>The shared IOSurface, (re)created at <paramref name="fw"/>×<paramref name="fh"/> pixels (zero when unavailable).
    /// [wave 4] Also what a visible live host hands a WebGPU run ("surfaceFor").</summary>
    private IntPtr SurfaceFor(int fw, int fh)
    {
        if (_surfaceFailed || fw <= 0 || fh <= 0) return IntPtr.Zero;
        if (_surface == IntPtr.Zero || fw != _surfW || fh != _surfH)
        {
            if (_surface != IntPtr.Zero) _retiredSurfaces.Add((_surface, Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5));
            _surface = SharedSurface.Create(fw, fh);
            _surfW = fw; _surfH = fh;
            if (_surface == IntPtr.Zero) _surfaceFailed = true;
        }
        // release surfaces nobody has drawn into for a while (a texture still bound to one keeps it alive anyway)
        for (int i = _retiredSurfaces.Count - 1; i >= 0; i--)
            if (Stopwatch.GetTimestamp() > _retiredSurfaces[i].Due) { SharedSurface.CFRelease(_retiredSurfaces[i].Surface); _retiredSurfaces.RemoveAt(i); }
        return _surface;
    }

    private (int, int, float) EditorWindowSize()
    {
        if (O.Offscreen || _presenter == null) return (O.EditorW, O.EditorH, O.Dpr > 0 ? O.Dpr : 1f);
        var s = _presenter.Window.Size;
        var fb = _presenter.Window.FramebufferSize;
        float dpr = s.X > 0 ? fb.X / (float)s.X : 1f;
        if (O.DprSet && O.Dpr > 0) dpr = O.Dpr;   // --dpr forces a pixel ratio (1 = cheaper present on retina)
        return (s.X, s.Y, dpr);
    }

    private string BuildInfoJson()
    {
        var last = _last;
        var j = new JsonObject
        {
            ["compiling"] = _compiling != null,
            ["good"] = _good?.Id,
        };
        if (last != null)
        {
            j["id"] = last.Id; j["ok"] = last.Success; j["ms"] = Math.Round(last.Ms); j["warnings"] = last.Warnings;
            j["errors"] = ToArray(last.Errors.Take(60));
        }
        return j.ToJsonString();
    }

    private (long, string[]) ConsoleSince(long mark, int max)
    {
        long end = _tee.Mark;
        if (mark >= end || max <= 0) return (end, Array.Empty<string>());
        var lines = _tee.Since(Math.Max(mark, end - Math.Max(max, 1)), max);
        return (end, lines.ToArray());
    }

    /// <summary>Recompile now and restart the run (Reload button / Ctrl+R / /editor/reload).</summary>
    private void ForceRebuild()
    {
        _builtSnap = null;
        if (_compiling == null) MaybeCompile(force: true);
        UpdateTitle();
    }

    private void AdvanceEditor(EditorCommand e, bool inDrive)
    {
        switch (e.Name)
        {
            case "reload":
                if (_target.IsNone) { Respond(e, new JsonObject { ["ok"] = false, ["error"] = "no project open (Project Manager)" }); return; }
                if (e.Phase == 0) { e.BuildBefore = _last?.Id ?? 0; ForceRebuild(); e.Phase = 1; e.ReloadFrom = _run?.Id ?? 0; return; }
                // wait for the new build's run to be up (or a failed build)
                if (_compiling != null) return;
                if (_last != null && !_last.Success && _last.Id > e.BuildBefore)
                { Respond(e, new JsonObject { ["ok"] = false, ["error"] = "build failed", ["errors"] = ToArray(_last.Errors.Take(40)) }); return; }
                if (_run == null || !_run.Loaded || _run.Id == e.ReloadFrom || _run.IsIdle) return;
                if (_run.Frames < 3) return;
                Respond(e, new JsonObject { ["ok"] = true, ["build"] = _good?.Id, ["run"] = _run.Id, ["loadMs"] = Math.Round(_run.LoadMs) });
                return;
            case "status":
                Respond(e, JsonNode.Parse(StatusJson())!.AsObject());
                return;
        }
        if (!inDrive || _run == null || !_run.Loaded || _run.Ended) return;   // wait for a running program
        var run = _run;
        if (run.EditorRpc == null)
        {
            if (run.IsIdle && _good == null) { Respond(e, new JsonObject { ["ok"] = false, ["error"] = "no successful build yet", ["errors"] = ToArray(_last?.Errors.Take(40) ?? Enumerable.Empty<string>()) }); return; }
            Respond(e, new JsonObject { ["ok"] = false, ["error"] = "this run has no editor (EngineConfig.Editor off, or not an editor host)" });
            return;
        }
        if (e.Name == "frames")
        {
            int n = int.TryParse(e.Query.GetValueOrDefault("n"), out var nn) ? Math.Clamp(nn, 1, 10_000) : 1;
            double dt = double.TryParse(e.Query.GetValueOrDefault("dt"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 1.0 / 60;
            for (int i = 0; i < n && !run.Ended; i++) StepFrame(run, dt);
            if (!O.Offscreen && !run.Ended) Present(run);
            e = new EditorCommand { Name = "state", Query = e.Query };
            var r = run.EditorRpc("state", e.Query);
            Respond(_active!, JsonNode.Parse(r)!.AsObject());
            return;
        }
        string result;
        try { result = run.EditorRpc(e.Name, e.Query); }
        catch (Exception ex) { result = new JsonObject { ["ok"] = false, ["error"] = ex.Message }.ToJsonString(); }
        e.Done.TrySetResult(result);
        if (ReferenceEquals(_active, e)) _active = null;
    }
}

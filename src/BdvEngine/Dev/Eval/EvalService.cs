using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;

namespace BdvEngine.Dev;

/// <summary>
/// The C# console of a running game (docs/native/console.md): evaluates C# statements and expressions inside the game's
/// process and load context, on its main thread between frames, with REPL state across evals. Every transport goes through
/// here: the live / editor host's <c>POST /eval</c>, <c>tools/bdv eval</c>, the F12 overlay console, <c>tsnet run
/// --status-port</c>, and <see cref="EvaluateAsync"/> from code.
///
/// <para><b>Compiling</b> needs Roslyn, which the engine does not reference: a host that has it (tools/Live, tools/tsnet/runner)
/// publishes a compile delegate under <see cref="CompilerKey"/>. Each snippet becomes one C# script submission chained to the
/// previous ones (variables, methods, types and usings carry over); the last expression without a semicolon is the result;
/// top-level <c>await</c> works. The game's and the engine's internal and private members are accessible.</para>
///
/// <para><b>Running</b>: the submission is loaded into the engine's own load context and started by <see cref="Pump"/> at the
/// start of a frame's update, under a synchronization context that brings every <c>await</c> continuation back to the main
/// thread. <see cref="EvalApi"/> (imported into every snippet) has the frame-aware awaits (<c>Frames</c>, <c>Seconds</c>,
/// <c>Until</c>), input injection, time control and <c>Shot</c>. Each eval has a timeout; loops in the snippet check it, so a
/// <c>while (true) { }</c> ends with an error instead of freezing the game.</para>
///
/// <para>Nothing runs when nothing is pending: <see cref="Pump"/> is three integer reads (no allocation, no lock).</para>
/// </summary>
public static class EvalService
{
    /// <summary><see cref="AppContext"/> data key under which a host publishes its compiler:
    /// <c>Func&lt;IDictionary&lt;string, object?&gt;, IDictionary&lt;string, object?&gt;&gt;</c> (tools/Live/EvalCompiler.cs).</summary>
    public const string CompilerKey = "BdvEngine.Eval.Compiler";

    /// <summary>Namespaces (and, for a type, its static members) every snippet sees. The game's root namespace is added
    /// automatically. A <c>using</c> typed in a snippet stays for the evals after it.</summary>
    public static List<string> Usings
    {
        get;
    } = new()
    {
        "System", "System.Linq", "System.Numerics", "System.Collections.Generic", "System.Threading.Tasks",
        "BdvEngine", "BdvEngine.Dev", "BdvEngine.Dev.EvalApi",
    };

    /// <summary>Timeout of an eval that does not name one (seconds).</summary>
    public static double DefaultTimeoutSeconds { get; set; } = 30;

    /// <summary>This process has a C# compiler (it runs under the live host, the editor host or tsnet run).</summary>
    public static bool Available => Compiler != null;

    internal static Func<IDictionary<string, object?>, IDictionary<string, object?>>? Compiler
        => AppContext.GetData(CompilerKey) as Func<IDictionary<string, object?>, IDictionary<string, object?>>;

    // ═════════════════════════════════════════════════════════════════════
    //  submitting (any thread)
    // ═════════════════════════════════════════════════════════════════════

    private static readonly ConcurrentQueue<EvalJob> s_inbox = new();
    private static int s_nextId;
    // pending work: jobs not finished, callbacks posted to the main thread, frame/time waiters (EvalWaits), frame captures
    internal static int s_jobs, s_posted;

    /// <summary>Queue a request; <paramref name="done"/> gets the reply JSON (on the main thread, or on the compiler's worker for
    /// a compile error). Options: <c>kind</c> = <c>cs</c> (default) | <c>complete</c> (<c>pos</c>) | <c>input</c> | <c>time</c>
    /// | <c>help</c> | <c>reset</c>; <c>timeout</c> (s), <c>depth</c>, <c>items</c>, <c>shot</c> (PNG path, taken after the eval),
    /// <c>shotSize</c> (WxH). Thread-safe. Returns the eval's id.</summary>
    public static int Submit(string code, IReadOnlyDictionary<string, string>? options, Action<string> done)
    {
        var job = new EvalJob(Interlocked.Increment(ref s_nextId), code ?? "", options ?? EmptyOptions, done);
        Interlocked.Increment(ref s_jobs);
        s_inbox.Enqueue(job);
        return job.Id;
    }

    /// <summary>Evaluate from code (tests, tools, the overlay console): the reply JSON.</summary>
    public static Task<string> EvaluateAsync(string code, IReadOnlyDictionary<string, string>? options = null)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Submit(code, options, s => tcs.TrySetResult(s));
        return tcs.Task;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyOptions = new Dictionary<string, string>();

    // ═════════════════════════════════════════════════════════════════════
    //  the main thread
    // ═════════════════════════════════════════════════════════════════════

    private static int s_mainThread = -1;
    internal static bool OnMainThread => Environment.CurrentManagedThreadId == s_mainThread;

    /// <summary>The engine calls this at the start of every frame's update (and hosts between frames while an eval is pending):
    /// start queued evals, resume awaiting ones, finish completed ones. Idle: three integer reads.</summary>
    public static void Pump()
    {
        if ((Volatile.Read(ref s_jobs) | Volatile.Read(ref s_posted) | Volatile.Read(ref EvalWaits.Count)) == 0)
            return;
        PumpCore();
    }

    /// <summary>For hosts: 0 nothing pending; 1 compiling / queued (pump, no frames needed); 2 waiting for frames or game time
    /// (step frames — as fast as you like); 3 an eval is running and waits for something else (step frames in real time).</summary>
    public static int HostState()
    {
        // (waits left behind by finished evals — a fire-and-forget loop — and game code's own waits progress with whatever
        // frames the host renders: they never make a headless host spin)
        bool running = Volatile.Read(ref s_running) > 0;
        if (Volatile.Read(ref FrameCapture.Pending) > 0 || running && Volatile.Read(ref EvalWaits.FrameCount) > 0)
            return 2;
        if (running)
            return 3;
        return (Volatile.Read(ref s_jobs) | Volatile.Read(ref s_posted)) != 0 ? 1 : 0;
    }

    private static readonly List<EvalJob> s_active = new();
    private static int s_running;
    private static bool s_pumping;

    private static void PumpCore()
    {
        if (s_pumping)
            return;   // a snippet that pumps (or a nested frame) — never re-enter
        s_pumping = true;
        try
        {
            if (s_mainThread < 0)
                s_mainThread = Environment.CurrentManagedThreadId;
            while (s_inbox.TryDequeue(out var j))
            {
                s_active.Add(j);
                j.Queued.Stop();
            }
            EvalWaits.Poll();
            DrainPosted();
            long now = Stopwatch.GetTimestamp();
            for (int i = 0; i < s_active.Count; i++)
            {
                var job = s_active[i];
                if (!job.Finished && now > job.Deadline)
                    TimeOut(job);
                if (!job.Finished)
                    Advance(job, i);
                if (job.Finished)
                {
                    s_active.RemoveAt(i);
                    i--;
                    Interlocked.Decrement(ref s_jobs);
                    if (job.Started)
                        Interlocked.Decrement(ref s_running);
                }
            }
        }
        finally { s_pumping = false; }
    }

    // ── callbacks posted to the main thread (await continuations) ──
    private static readonly ConcurrentQueue<(EvalJob? Job, SendOrPostCallback Cb, object? State)> s_posts = new();

    internal static void Post(EvalJob? job, SendOrPostCallback cb, object? state)
    {
        s_posts.Enqueue((job, cb, state));
        Interlocked.Increment(ref s_posted);
    }

    private static void DrainPosted()
    {
        // only what was queued before this pump: a continuation that posts again (await Task.Yield() in a loop) runs next frame
        int n = Volatile.Read(ref s_posted);
        for (int i = 0; i < n && s_posts.TryDequeue(out var p); i++)
        {
            Interlocked.Decrement(ref s_posted);
            RunAs(p.Job, p.Cb, p.State);
        }
    }

    /// <summary>The eval whose code runs right now on the main thread (null outside evals).</summary>
    internal static EvalJob? Current
    {
        get; private set;
    }

    internal static void RunAs(EvalJob? job, SendOrPostCallback cb, object? state)
    {
        var prevCtx = SynchronizationContext.Current;
        var prevJob = Current;
        long prevDeadline = EvalGuard.Deadline;
        SynchronizationContext.SetSynchronizationContext(job?.Context ?? EvalSyncContext.Free);
        Current = job;
        // a timed-out eval's leftovers (continuations still posted) stop at their next loop iteration
        EvalGuard.Deadline = job == null ? long.MaxValue : !job.Finished ? job.Deadline : job.TimedOut ? 0 : long.MaxValue;
        try
        {
            cb(state);
        }
        catch (Exception e)
        {
            // an `async void` in a snippet (or game code awaiting EvalApi on the main thread) that threw
            if (job is { Finished: false })
                job.Fail(e);
            else
                Console.Error.WriteLine($"[eval] unhandled exception in a continuation: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            Current = prevJob;
            EvalGuard.Deadline = prevDeadline;
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  one eval, step by step
    // ═════════════════════════════════════════════════════════════════════

    private static object? s_session;          // the compiler's REPL state (opaque): declarations so far, committed evals only
    private static readonly Dictionary<int, object> s_instances = new();   // eval id → its submission object (what later evals' forwards reach)
    private static bool s_compiling;           // one compile at a time: a snippet sees the declarations of the evals before it
    private static readonly string s_runToken = Guid.NewGuid().ToString("N")[..8];

    private static void Advance(EvalJob job, int index)
    {
        switch (job.Phase)
        {
            case EvalPhase.Queued:
                if (job.Kind is not "cs" and not "complete")
                {
                    RunBuiltin(job);
                    return;
                }
                // submissions chain in order: wait for the jobs before this one to be compiled and started
                if (s_compiling)
                    return;
                for (int k = 0; k < index; k++)
                    if ((s_active[k].Phase is EvalPhase.Queued or EvalPhase.Compiling or EvalPhase.Compiled) && (s_active[k].Kind is "cs" or "complete"))
                        return;
                StartCompile(job);
                return;
            case EvalPhase.Compiling:
                if (job.CompileTask is { IsCompleted: true } t)
                {
                    s_compiling = false;
                    Compiled(job, t);
                }
                return;
            case EvalPhase.Compiled:
                Start(job);
                return;
            case EvalPhase.Running:
                if (job.Await != null)
                {
                    if (job.Await.IsCompleted)
                        Completed(job);
                }
                else if (job.Body is { IsCompleted: true })
                    Completed(job);
                return;
            case EvalPhase.Shooting:
                if (job.ShotTask is { IsCompleted: true } st)
                    job.FinishWithShot(st);
                return;
        }
    }

    private static void StartCompile(EvalJob job)
    {
        var compiler = Compiler;
        if (compiler == null)
        {
            job.Finish(EvalReply.Error(job, "unavailable", "no C# compiler in this process: evals need a host with Roslyn — tools/bdv-live, " +
                "tools/bdv-editor or tsnet run (a plain `dotnet run` game has none)"));
            return;
        }
        if (job.Code.Trim().Length == 0 && job.Kind == "cs")
        {
            job.Finish(EvalReply.Ok(job, hasValue: false, value: null));
            return;
        }
        var req = new Dictionary<string, object?>
        {
            ["mode"] = job.Kind == "complete" ? "complete" : "compile",
            ["code"] = job.Code,
            ["session"] = s_session,
            ["file"] = "eval",
            ["guard"] = "global::BdvEngine.Dev.EvalGuard.Tick();",
        };
        var (asms, pub) = EvalReferences.Collect();
        req["assemblies"] = asms;
        req["publicize"] = pub;
        req["usings"] = EvalReferences.UsingsFor(asms);
        req["prelude"] = Dbg.ViewSource();
        req["eval"] = job.Id;
        req["name"] = $"bdv-eval-{s_runToken}-{job.Id}";
        if (job.Kind == "complete" && int.TryParse(job.Opt("pos"), out var pos))
            req["position"] = pos;
        job.Phase = EvalPhase.Compiling;
        s_compiling = true;
        job.CompileClock.Start();
        job.CompileTask = Task.Run(() => compiler(req));
    }

    private static void Compiled(EvalJob job, Task<IDictionary<string, object?>> t)
    {
        job.CompileClock.Stop();
        if (t.IsFaulted)
        {
            job.Finish(EvalReply.Error(job, "compiler", t.Exception!.GetBaseException().Message));
            return;
        }
        var r = t.Result;
        job.Compile = r;
        if (job.Kind == "complete")
        {
            job.Finish(EvalReply.Completions(job, r));
            return;
        }
        if (r.TryGetValue("ok", out var ok) && ok is true)
        {
            job.Phase = EvalPhase.Compiled;
            Start(job);
            return;
        }
        job.Finish(EvalReply.CompileError(job, r));
    }

    private static void Start(EvalJob job)
    {
        var r = job.Compile!;
        var pe = (byte[])r["pe"]!;
        var pdb = r.TryGetValue("pdb", out var p) ? p as byte[] : null;
        int slot = (int)r["slot"]!;
        try
        {
            var alc = AssemblyLoadContext.GetLoadContext(typeof(EvalService).Assembly) ?? AssemblyLoadContext.Default;
            EnsureResolver(alc);
            var asm = alc.LoadFromStream(new MemoryStream(pe), pdb != null ? new MemoryStream(pdb) : null);
            var type = asm.GetType((string)r["type"]!, throwOnError: true)!;
            var factory = type.GetMethod((string)r["method"]!, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                          ?? throw new MissingMethodException("the submission's factory");
            job.Phase = EvalPhase.Running;
            job.Started = true;
            Interlocked.Increment(ref s_running);
            job.RunClock.Start();
            job.FramesAtStart = Engine.FramesRendered;
            job.TimeAtStart = Time.Total;
            var states = new object?[slot + 1];   // [0] globals (none), [1] this submission's object
            RunAs(job, _ =>
            {
                try
                {
                    job.Body = (Task<object>)factory.Invoke(null, new object?[] { states })!;
                }
                catch (TargetInvocationException e) { job.Body = Task.FromException<object>(e.InnerException ?? e); }
            }, null);
            // the submission's constructor ran (it stores itself in its slot first): its declarations become the REPL state
            if (states[slot] is { } instance)
            {
                s_instances[job.Id] = instance;
                s_session = r["session"];
                if (r.TryGetValue("live", out var lv) && lv is int[] live)
                {
                    var keep = new HashSet<int>(live);
                    foreach (var k in s_instances.Keys.ToList())
                    if (!keep.Contains(k))
                        s_instances.Remove(k);   // nothing reaches it any more
                }
            }
            if (job.Body!.IsCompleted)
                Completed(job);
        }
        catch (Exception e)
        {
            job.Finish(EvalReply.Exception(job, e is TargetInvocationException { InnerException: { } ie } ? ie : e));
        }
    }

    private static void Completed(EvalJob job)
    {
        var body = job.Await ?? (Task)job.Body!;
        if (body.IsFaulted)
        {
            job.Finish(EvalReply.Exception(job, body.Exception!.InnerExceptions.Count == 1 ? body.Exception.InnerException! : body.Exception));
            return;
        }
        if (body.IsCanceled)
        {
            job.Finish(EvalReply.Error(job, "canceled", "the eval was canceled"));
            return;
        }
        object? value = job.Await != null ? TaskResult(job.Await) : job.Body!.Result;
        // a Task as the result (an async call without await): wait for it like the console of an async runtime would
        if (value is Task inner && job.Await == null)
        {
            job.Await = inner;
            if (!inner.IsCompleted)
                return;
            Completed(job);
            return;
        }
        job.RunClock.Stop();
        bool hasValue = job.Compile!.TryGetValue("hasValue", out var hv) && hv is true;
        var json = EvalReply.Ok(job, hasValue, value);
        var shot = job.Opt("shot");
        if (shot != null)
        {
            var (w, h) = ParseSize(job.Opt("shotSize"));
            job.PendingReply = json;
            job.Phase = EvalPhase.Shooting;
            job.ShotTask = FrameCapture.Request(Path.GetFullPath(shot), w, h);
            return;
        }
        job.Finish(json);
    }

    private static AssemblyLoadContext? s_resolverOn;

    /// <summary>A submission references the game by name. Under the live host the game shares the engine's load context; a host
    /// that loads the game into a context of its own (tsnet run) needs this: names resolve to assemblies already loaded.</summary>
    private static void EnsureResolver(AssemblyLoadContext alc)
    {
        if (s_resolverOn == alc)
            return;
        s_resolverOn = alc;
        Func<AssemblyLoadContext, AssemblyName, Assembly?> handler = (_, name) =>
        {
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (a.IsDynamic || a.GetName().Name != name.Name)
                    continue;
                var ctx = AssemblyLoadContext.GetLoadContext(a);
                if (ctx == alc || ctx is { IsCollectible: false })
                    return a;   // never another live-host run's (collectible) copy
            }
            return null;
        };
        alc.Resolving += handler;
        // [malleus-glue] a handler from this (collectible) engine copy on a collectible context's own event keeps that context
        // loaded after Unload: under the live host every run that answered one eval stayed in memory (#51). Off at the run's end.
        if (alc.IsCollectible)
            LiveHosting.AtExit(() => { alc.Resolving -= handler; s_resolverOn = null; });
    }

    private static object? TaskResult(Task t)
    {
        var tt = t.GetType();
        if (!tt.IsGenericType)
            return null;
        var p = tt.GetProperty("Result");
        var v = p?.GetValue(t);
        return v?.GetType().FullName == "System.Threading.Tasks.VoidTaskResult" ? null : v;
    }

    internal static (int W, int H) ParseSize(string? s)
    {
        if (string.IsNullOrEmpty(s))
            return (0, 0);
        var parts = s.ToLowerInvariant().Split('x');
        return parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) ? (w, h) : (0, 0);
    }

    private static void TimeOut(EvalJob job)
    {
        string what = EvalWaits.Describe(job) ?? (job.Phase switch
        {
            EvalPhase.Compiling => "compiling",
            EvalPhase.Shooting => "taking the screenshot",
            _ => "running (waiting for a task that did not complete)",
        });
        job.TimedOut = true;
        job.Finish(EvalReply.Error(job, "timeout", $"the eval did not finish in {job.TimeoutS:0.###} s: {what}" +
            (Time.Paused ? " — the game is paused (Time.Paused): game time does not advance" : "")));
        job.Cancel.Cancel();
        EvalWaits.CancelFor(job);
        VirtualInput.ReleaseOwnedBy(job);   // keys it pressed and never released
    }

    // ═════════════════════════════════════════════════════════════════════
    //  built-in requests (no compiler)
    // ═════════════════════════════════════════════════════════════════════

    private static void RunBuiltin(EvalJob job)
    {
        try
        {
            switch (job.Kind)
            {
                case "input":
                    {
                        job.Phase = EvalPhase.Running;
                        job.Started = true;
                        Interlocked.Increment(ref s_running);
                        job.RunClock.Start();
                        job.FramesAtStart = Engine.FramesRendered;
                        job.TimeAtStart = Time.Total;
                        RunAs(job, _ => job.Await = InputScript.RunAsync(job.Code), null);
                        job.Compile = new Dictionary<string, object?> { ["hasValue"] = true };
                        job.Body = null;
                        if (job.Await.IsCompleted)
                            Completed(job);
                        return;
                    }
                case "time":
                    {
                        if (job.Opt("pause") is { } pz)
                            Time.Paused = pz is "1" or "true" or "yes";
                        if (job.Opt("resume") is not null)
                            Time.Paused = false;
                        if (double.TryParse(job.Opt("scale"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var sc))
                            Time.Scale = (float)Math.Max(0, sc);
                        if (int.TryParse(job.Opt("step"), out var st) && st > 0)
                            Time.Step(st);
                        job.Finish(EvalReply.Ok(job, true, EvalApi.TimeState()));
                        return;
                    }
                case "help":
                    job.Finish(EvalReply.Ok(job, true, Dbg.Help() + "\n\n" + EvalApi.ApiHelp));
                    return;
                case "reset":
                    ResetSession();
                    job.Finish(EvalReply.Ok(job, true, "REPL state cleared (variables, methods and types of earlier evals are gone)"));
                    return;
                default:
                    job.Finish(EvalReply.Error(job, "request", $"unknown kind '{job.Kind}' (cs, complete, input, time, help, reset)"));
                    return;
            }
        }
        catch (Exception e) { job.Finish(EvalReply.Exception(job, e)); }
    }

    /// <summary>The submission object of eval <paramref name="evalId"/> of this run: what later evals' forwarding members read
    /// that eval's variables through, and call its methods on (generated code; docs/native/console.md "Inside").</summary>
    public static object Instance(int evalId)
        => s_instances.TryGetValue(evalId, out var o) ? o : throw new InvalidOperationException($"eval {evalId}'s state is gone (/eval/reset, or a reload)");

    /// <summary>Forget the REPL state: the next eval starts with no earlier declarations.</summary>
    public static void ResetSession()
    {
        s_session = null;
        s_instances.Clear();
    }

    /// <summary>The entries a host puts in the engine's ops dictionary (Dev/LiveHosting.cs): <c>"eval"</c>
    /// <c>Func&lt;string, IDictionary&lt;string, string&gt;, Action&lt;string&gt;, int&gt;</c> (= <see cref="Submit"/>),
    /// <c>"evalState"</c> <c>Func&lt;int&gt;</c> (= <see cref="HostState"/>), <c>"evalPump"</c> <c>Action</c> (= <see cref="Pump"/>).</summary>
    internal static void AddHostOps(IDictionary<string, object?> ops)
    {
        ops["eval"] = (Func<string, IDictionary<string, string>, Action<string>, int>)((code, opts, done) =>
            Submit(code, new Dictionary<string, string>(opts), done));
        ops["evalState"] = (Func<int>)HostState;
        ops["evalPump"] = (Action)Pump;
    }

    /// <summary>The engine starts: remember the main thread; native games under a host with a compiler get the F12 console.</summary>
    internal static void EngineStarted()
    {
        s_mainThread = Environment.CurrentManagedThreadId;
        if (Available && !DevConsole.Enabled)
        {
            DevConsole.Enabled = true;
            DevConsole.PageUsesBackquote = true;   // a native game: only F12 toggles (the backquote is often a game key)
        }
    }
}

internal enum EvalPhase
{
    Queued, Compiling, Compiled, Running, Shooting, Done
}

/// <summary>One request on its way through <see cref="EvalService"/>.</summary>
internal sealed class EvalJob
{
    public readonly int Id;
    public readonly string Code;
    public readonly IReadOnlyDictionary<string, string> Options;
    public readonly string Kind;
    private readonly Action<string> _done;
    public EvalPhase Phase;
    public bool Finished, Started, TimedOut;
    public readonly long Deadline;
    public readonly double TimeoutS;
    public readonly CancellationTokenSource Cancel = new();
    public readonly EvalSyncContext Context;
    public Task<IDictionary<string, object?>>? CompileTask;
    public IDictionary<string, object?>? Compile;
    public Task<object>? Body;
    public Task? Await;
    public Task<FrameCapture.Result>? ShotTask;
    public string? PendingReply;
    public readonly Stopwatch Queued = Stopwatch.StartNew(), CompileClock = new(), RunClock = new(), Total = Stopwatch.StartNew();
    public int FramesAtStart;
    public double TimeAtStart;
    public List<string>? Log;

    public EvalJob(int id, string code, IReadOnlyDictionary<string, string> options, Action<string> done)
    {
        Id = id;
        Code = code;
        Options = options;
        _done = done;
        Kind = options.TryGetValue("kind", out var k) && !string.IsNullOrEmpty(k) ? k : "cs";
        TimeoutS = double.TryParse(Opt("timeout"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t) && t > 0
            ? t : EvalService.DefaultTimeoutSeconds;
        Deadline = Stopwatch.GetTimestamp() + (long)(Math.Min(TimeoutS, 86400) * Stopwatch.Frequency);
        Context = new EvalSyncContext(this);
    }

    public string? Opt(string key) => Options.TryGetValue(key, out var v) ? v : null;

    public void Finish(string json)
    {
        if (Finished)
            return;
        Finished = true;
        Phase = EvalPhase.Done;
        try
        {
            _done(json);
        }
        catch (Exception e) { Console.Error.WriteLine($"[eval] reply callback threw: {e.Message}"); }
    }

    public void Fail(Exception e) => Finish(EvalReply.Exception(this, e));

    public void FinishWithShot(Task<FrameCapture.Result> st)
    {
        var reply = PendingReply ?? EvalReply.Ok(this, false, null);
        Finish(st.IsCompletedSuccessfully ? EvalReply.WithShot(reply, st.Result) : EvalReply.WithShotError(reply, st.Exception?.GetBaseException().Message ?? "canceled"));
    }
}

/// <summary>The synchronization context evals run under: every continuation goes back to the engine's main thread (the
/// next <see cref="EvalService.Pump"/>), with its eval's timeout and context restored.</summary>
internal sealed class EvalSyncContext : SynchronizationContext
{
    private readonly EvalJob? _job;
    public EvalSyncContext(EvalJob? job) => _job = job;
    /// <summary>For game code that awaits <see cref="EvalApi"/> waits outside an eval.</summary>
    public static readonly EvalSyncContext Free = new(null);
    public override void Post(SendOrPostCallback d, object? state) => EvalService.Post(_job, d, state);
    public override void Send(SendOrPostCallback d, object? state)
    {
        if (EvalService.OnMainThread)
            d(state);
        else
        {
            using var done = new ManualResetEventSlim();
            EvalService.Post(_job, s => { try { d(s); } finally { done.Set(); } }, state);
            done.Wait();
        }
    }
    public override SynchronizationContext CreateCopy() => this;
}

/// <summary>The loop guard the compiler puts at the top of every loop body of a snippet.</summary>
public static class EvalGuard
{
    /// <summary>Stopwatch ticks after which the running eval's loops throw (long.MaxValue outside evals).</summary>
    internal static long Deadline = long.MaxValue;

    /// <summary>Called in snippet loops: throws <see cref="EvalTimeoutException"/> once the eval's timeout has passed.</summary>
    public static void Tick()
    {
        if (Stopwatch.GetTimestamp() > Deadline)
            Throw();
    }

    private static void Throw()
    {
        Deadline = long.MaxValue;   // the snippet's catch / finally blocks may still run their own loops
        throw new EvalTimeoutException();
    }
}

/// <summary>A loop in an eval ran past the eval's timeout.</summary>
public sealed class EvalTimeoutException : Exception
{
    public EvalTimeoutException() : base("the eval's timeout passed while a loop in it was still running (EvalGuard)") { }
}

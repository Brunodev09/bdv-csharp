using System.Collections.Generic;

namespace BdvEngine.Dev;

/// <summary>
/// The engine side of the live host (<c>tools/Live</c>, AGENTS.md "Live reload").
///
/// <para>The host compiles a sketch or an example project in memory and runs it inside a collectible
/// AssemblyLoadContext that also holds a <b>fresh copy of this assembly</b>, so every engine static
/// (registries, caches, settings) starts clean on every reload — a reload behaves like a new process.
/// When the program calls <see cref="Engine.Run"/>, the engine notices the host (an entry published with
/// <see cref="AppContext.SetData"/> under <see cref="HostKey"/>) and, instead of opening its own window,
/// renders into an offscreen target inside a private, hidden GL context. The host steps frames, captures
/// and presents them; when the run ends the context is destroyed, which frees every GPU object the run
/// created. Only BCL and Silk.NET types cross the boundary (the host never loads engine types).</para>
///
/// <para>Contract (all keys optional unless noted). Host → engine, an <c>IDictionary&lt;string, object?&gt;</c>:
/// <c>"drive"</c> (required) <c>Action&lt;IDictionary&lt;string, object?&gt;&gt;</c> — called once the game is loaded, with
/// the engine's ops; blocks for as long as the run lives. <c>"presenter"</c> <c>IWindow?</c> — the visible
/// window whose input the run receives (null = headless). <c>"dpr"</c> <c>float</c> offscreen pixel ratio (missing: 1;
/// [fontsharp] 0 with a presenter: the ratio its window shows the target at, 1:1, followed as the window changes).
/// <c>"mute"</c> <c>bool</c>. <c>"overlay"</c> <c>Func&lt;string?&gt;</c> — text drawn on top of the frame (compile errors).
/// <c>"args"</c> <c>string[]</c> — the run's command line (<see cref="CommandLineArgs"/>). <c>"exit"</c> <c>Action&lt;int&gt;</c> —
/// told about <see cref="Exit"/>. <c>"viewProxy"</c> <c>Func&lt;IView, Func&lt;Vector2D&lt;int&gt;&gt;, Func&lt;Vector2D&lt;int&gt;&gt;, IView&gt;</c> —
/// wraps the hidden window so ImGui sees the offscreen size (the wrapper type must live in the host).</para>
/// <para>Engine → host ops: <c>"window"</c> (the run's hidden <c>IWindow</c>, whose GL context is the run's);
/// <c>"frame"</c> <c>Func&lt;double, int&gt;</c> — update + render one frame with that delta, returns 1 once the
/// program asked to close; <c>"readback"</c> <c>Func&lt;byte[]?, (byte[] Rgba, int W, int H)&gt;</c> — the last frame,
/// bottom-up RGBA; <c>"stats"</c> <c>Func&lt;(int DrawCalls, int Fps, int W, int H, int FbW, int FbH)&gt;</c>;
/// <c>"capture"</c> <c>(string? Path, int Frame)</c> — the program's own <c>--shot</c> request.</para>
/// </summary>
public static class LiveHosting
{
    /// <summary><see cref="AppContext"/> data key the live host publishes its entry under.</summary>
    public const string HostKey = "BdvEngine.Live.Host";

    internal static IDictionary<string, object?>? Host => AppContext.GetData(HostKey) as IDictionary<string, object?>;

    /// <summary>True while this program runs inside the live host (<c>tools/Live</c>): rendering is offscreen,
    /// frames are stepped by the host and the program is restarted on every save.</summary>
    public static bool IsHosted => Host != null;

    /// <summary>This run is hosted by an editor host (<c>tools/bdv-editor</c>): it renders the whole editor
    /// window.</summary>
    public static bool IsEditorHost => Host is { } host && host.TryGetValue("editor", out var editor) && editor is true;

    /// <summary>The program's command line: under the live host, the run's arguments (the host rewrites
    /// <c>Environment.GetCommandLineArgs()</c> in hosted code to this); otherwise
    /// <see cref="Environment.GetCommandLineArgs"/>. Element 0 is the program path, as usual.</summary>
    public static string[] CommandLineArgs()
        => Host is { } h && h.TryGetValue("args", out var a) && a is string[] args ? (string[])args.Clone() : Environment.GetCommandLineArgs();

    /// <summary>What <c>Environment.Exit(code)</c> becomes when the live host compiles a program: ends the
    /// run (the host reports the exit code and stays up) instead of killing the host process. Outside the
    /// host it is <c>Environment.Exit</c>.</summary>
    public static void Exit(int exitCode)
    {
        var host = Host;
        if (host == null)
            Environment.Exit(exitCode);
        if (host!.TryGetValue("exit", out var e) && e is Action<int> notify)
            notify(exitCode);
        throw new LiveExitException(exitCode);
    }

    // ── [malleus-glue] end-of-program hooks (REQUESTS #51) ──
    private static readonly List<Action> _atExit = new();

    /// <summary>[malleus-glue] Run <paramref name="action"/> when this program ends — what engine and game code use instead of
    /// <c>AppDomain.CurrentDomain.ProcessExit</c>. Outside the live host it IS a ProcessExit handler. Under the host the program
    /// is a run that ends long before the process does: a ProcessExit handler would be called only at the host's exit and,
    /// worse, the process-wide event would hold the delegate — and through it the run's whole load context (engine copy,
    /// game, world, GPU wrappers: 1–2 GB for MALLEUS) — alive after every reload. Hosted, the action runs at the run's
    /// teardown instead, and nothing is registered process-wide. Thread-safe; exceptions are logged.</summary>
    public static void AtExit(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!IsHosted)
        {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { action(); } catch (Exception e) { Console.Error.WriteLine("[exit] " + e.Message); } };
            return;
        }
        lock (_atExit)
            _atExit.Add(action);
    }

    /// <summary>[malleus-glue] The hosted teardown runs the <see cref="AtExit"/> actions (once, newest first).</summary>
    internal static void RunAtExit()
    {
        Action[] all;
        lock (_atExit)
        {
            all = _atExit.ToArray();
            _atExit.Clear();
        }
        for (int i = all.Length - 1; i >= 0; i--)
            try
            {
                all[i]();
            }
            catch (Exception e) { Console.Error.WriteLine($"[live] teardown: an exit hook threw {e.GetType().Name}: {e.Message}"); }
    }
}

/// <summary>Thrown by <see cref="LiveHosting.Exit"/> to unwind a hosted program that asked to exit.</summary>
public sealed class LiveExitException : Exception
{
    public int ExitCode
    {
        get;
    }
    public LiveExitException(int exitCode) : base($"program exited with code {exitCode}") => ExitCode = exitCode;
}

/// <summary>The live host's idle screen: an empty dark scene; the host's status text (compile errors,
/// the last crash) is drawn on top by the engine's live overlay.</summary>
public static class LiveIdle
{
    public static void Run() => Sketch.Run(
        setup: w => w.Environment.Sky = new System.Numerics.Vector3(0.06f, 0.065f, 0.08f),
        title: "BdvLive");
}

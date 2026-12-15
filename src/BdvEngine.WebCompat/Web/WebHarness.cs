using System.Globalization;
using System.Text;
using BdvEngine.Dom;
using BdvEngine.Js;
using BdvEngine.Three;
using JsRt = BdvEngine.Js.Js;

namespace BdvEngine.Web;

/// <summary>
/// Deterministic page runs for comparisons with Chrome (<c>--vt "seed=1;frames=60;…"</c>): the engine side of
/// <c>tools/tsnet/web/vtime.js</c>, the protocol <c>tools/tsnet/web/chrome_shots.mjs</c> captures the TS originals with.
/// <list type="number">
/// <item>Math.random is mulberry32(<c>seed</c>), counted; three's uuids draw from their own mulberry32(<c>uuidSeed</c>).</item>
/// <item>Virtual time: performance.now() and rAF timestamps read <see cref="Now"/>: 0 until the clock starts (<c>start</c> =
///   <c>playing</c>: the first frame that begins with <c>window.game.mode === 'playing'</c>; <c>fonts</c> / <c>load</c>: the first
///   frame), then frame k sees k·1000/fps. Exactly <c>frames</c> animation frames run; after that rAF callbacks and
///   animation loops are held (timers, tasks and the DOM keep running, the canvas keeps its last frame).</item>
/// <item><c>dateNow=1700000000000</c>: Date.now() is that epoch + the virtual clock (vtime.js <c>cfg.dateNow</c>).</item>
/// <item>localStorage and IndexedDB start empty and are not written (Chrome's fresh profile; <c>storage=1</c> keeps the saved
///   ones: a save made in one run loads in the next — chrome_page.mjs <c>--state</c> / <c>--ls</c>). When
///   the frames are done, CSS animations / transitions are settled (finite → end, infinite → t = 0) and SMIL is paused at
///   0 s, as chrome_page.mjs does before its screenshot (<c>settle=0</c> keeps them running).</item>
/// <item><c>pause=1</c>: just before the first callback that runs with mode 'playing', <c>game.sim.world.clock.speedIndex = 0</c>.</item>
/// <item><c>skipLoading=1</c>: the renderers' animation loops (the game's frame()) do not run while mode is 'loading'.</item>
/// <item><c>eval</c> (<c>a.b = 1; dbg.step(6); dbg.focus(92, 42, 56)</c>) runs after <c>pre</c> frames, then <c>frames</c> more;
///   <c>end=dbg.state()</c> (before <c>eval</c> in the spec) runs once every frame ran, and prints its result.</item>
/// <item>With <c>--shot</c>, the capture is taken once the frames are done and <c>hold</c> more engine frames have run (toast
///   timers expire), at the same state Chrome screenshots.</item>
/// </list>
/// Checkpoints (Math.random calls, the sim digest Chrome's sidecar records) are printed as <c>[vt] {json}</c> lines.
/// </summary>
public sealed class WebHarness
{
    public double Now
    {
        get; private set;
    }
    public long RandomCalls, UuidCalls;
    public int Frame, Advanced, Budget, Held;
    readonly double _step;
    readonly string _start;
    readonly bool _pause, _skipLoading;
    readonly string? _eval, _end;
    readonly bool _settle;
    bool _endDone;
    readonly int _pre, _frames, _hold;
    bool _running, _paused, _evalDone, _done;
    int _heldAfterDone;
    readonly Func<double> _rnd, _urnd;

    public static WebHarness? Current
    {
        get; private set;
    }

    WebHarness(Dictionary<string, string> o)
    {
        string Get(string k, string d) => o.TryGetValue(k, out var v) ? v : d;
        uint seed = (uint)ParseNum(Get("seed", "1")), useed = (uint)ParseNum(Get("uuidSeed", "24301"));
        _rnd = Mulberry(seed);
        _urnd = Mulberry(useed);
        _step = 1000.0 / ParseNum(Get("fps", "60"));
        _start = Get("start", "playing");
        _pause = Get("pause", "1") != "0";
        _skipLoading = Get("skipLoading", "1") != "0";
        _eval = o.TryGetValue("eval", out var ev) && ev.Trim().Length > 0 ? ev : null;
        _end = o.TryGetValue("end", out var en) && en.Trim().Length > 0 ? en : null;
        _settle = Get("settle", "1") != "0";
        _frames = (int)ParseNum(Get("frames", "60"));
        _pre = (int)ParseNum(Get("pre", _eval != null ? "1" : "0"));
        _hold = (int)ParseNum(Get("hold", "0"));
        Budget = _eval != null ? _pre : _frames;
        _running = _start == "load" || _start == "ready";
        // start=ready: the clock runs from the first frame; the frame budget counts from the first frame that begins with
        // window.__ready set (the page's own "booted" flag), so an async boot taking more or fewer frames does not shift it
        if (_start == "ready")
        {
            _readyBudget = Budget;
            Budget = int.MaxValue;
        }
        // vaudio=1 (vtime.js cfg.vaudio): live AudioContexts render on the page's frames up to the virtual clock — their
        // currentTime (whole 128-frame quanta of the virtual time) and audio events no longer depend on the wall clock
        _vaudio = Get("vaudio", "0") != "0";
        // vtimers=1 (chrome_page.mjs --vtimers 1): the page's timers on the virtual clock once it runs (see TimerAdvance), the
        // input / eval steps between the frames before the next frame's timers (BeforeTimers, called by the web host)
        VirtualTimers = Get("vtimers", "0") != "0";
        if (_vaudio)
            BdvEngine.WebAudio.Internal.LiveOutput.Deterministic = true;
        // input=<frame>:<action> <args>,… (chrome_page.mjs --input): page input through the OS-event path after that many
        // clock frames (counted like `frames`: from the clock start, or from __ready with start=ready), before the next
        // frame — `150:keydown KeyD,175:keyup KeyD,220:key KeyK,300:click 640 360`; `400:eval dbg.kill()` runs statements of
        // the eval runner at that frame (game actions between inputs; chrome_page.mjs `--input "400:eval dbg.kill()"`).
        // Items are separated by the commas that start a new `<frame>:` (an eval's own arguments keep theirs).
        if (o.TryGetValue("input", out var inp))
            foreach (var item in System.Text.RegularExpressions.Regex.Split(inp, @",(?=\s*\d+\s*:)").Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                int c = item.IndexOf(':');
                if (c <= 0 || !int.TryParse(item[..c], out int f))
                {
                    Console.Error.WriteLine($"[vt] input: bad step '{item}'");
                    continue;
                }
                _inputs.Add((f, item[(c + 1)..].Trim()));
            }
    }
    int _readyBudget = -1, _readyAt;
    /// <summary><c>vtimers=1</c>: page timers on the virtual clock (vtime.js <c>cfg.vtimers</c>).</summary>
    public bool VirtualTimers
    {
        get;
    }
    /// <summary>The virtual clock runs (from the start for <c>start=load|ready</c>, once the game plays for <c>start=playing</c>).</summary>
    public bool Running => _running;
    int _advancedAtTimers = -1;
    bool _clockedTimers;
    /// <summary>With <see cref="VirtualTimers"/>: how far the page's timers advance this frame (ms) — a step for each frame
    /// the virtual clock advanced, nothing while frames are held, the frame clock's delta before the clock runs (timers of
    /// the loading phase stay on real time in Chrome: the engine's frame time stands for it).</summary>
    public double TimerAdvance(double frameTime, double timersNow)
    {
        if (!_running)
            return Math.Max(0, frameTime - timersNow);
        // (the frame the clock starts still advances like the frames before it: the clock's own steps count from there)
        if (!_clockedTimers)
        {
            _clockedTimers = true;
            _advancedAtTimers = Advanced;
            return Math.Max(0, frameTime - timersNow);
        }
        double ms = (Advanced - _advancedAtTimers) * _step;
        _advancedAtTimers = Advanced;
        return Math.Max(0, ms);
    }
    readonly bool _vaudio;
    readonly List<(int frame, string action)> _inputs = new();
    void RunInputs()
    {
        foreach (var (f, action) in _inputs)
        {
            if (_readyAt + f != Advanced)
                continue;
            var parts = action.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            if (parts[0] == "eval")
            {
                // a game action at this frame (`dbg.kill()`, `dbg.pass()`, `a.b = 1`): run like the spec's eval, then its microtasks
                Mark("input" + f);
                Eval(action[4..].Trim());
                JsEventLoop.RunMicrotasks();
                continue;
            }
            object?[] args = parts.Skip(1).Select(x => double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? (object?)d : x).ToArray();
            string name = parts[0] switch
            {
                "key" => "__key",
                "keydown" => "__keydown",
                "keyup" => "__keyup",
                "click" => "__click",
                "pointer" => "__pointer",
                _ => ""
            };
            if (Environment.GetEnvironmentVariable("BDV_VT_INPUTLOG") == "1")
            {
                string hit = "";
                if (args.Length >= 2 && args[0] is double hx && args[1] is double hy && DOM.document.elementFromPoint(hx, hy) is Element he)
                    hit = $" over {he.tagName.ToLowerInvariant()}.{he.className}";
                Console.Error.WriteLine($"[vt] input @{f}: {action}{hit} (locked={InputManager.CursorLocked}, routed={InputManager.Routed}, viewport={DOM.ViewportWidth}x{DOM.ViewportHeight})");
            }
            if (name.Length == 0 || !InputBuiltin(name, args))
                Console.Error.WriteLine($"[vt] input: unknown action '{action}'");
        }
    }

    static double ParseNum(string s) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt64(s[2..], 16) : double.Parse(s, CultureInfo.InvariantCulture);

    /// <summary>mulberry32 exactly as the JS (`a = (a + 0x6d2b79f5) | 0; …`).</summary>
    public static Func<double> Mulberry(uint seed)
    {
        int a = (int)(seed != 0 ? seed : 0x9e3779b9);
        return () =>
        {
            a = unchecked(a + 0x6d2b79f5);
            int t = unchecked((a ^ (int)((uint)a >> 15)) * (1 | a));
            t = unchecked((t + (t ^ (int)((uint)t >> 7)) * (61 | t)) ^ t);
            return (uint)(t ^ (int)((uint)t >> 14)) / 4294967296.0;
        };
    }

    /// <summary>Parse <c>--vt</c> ("k=v;k=v", eval may contain '=' — it is last or quoted by its key) and install.</summary>
    public static WebHarness? Install(string? spec)
    {
        if (spec == null)
            return null;
        var o = new Dictionary<string, string>();
        // eval= takes the rest of the spec (its statements contain ';' and '=')
        int ei = spec.IndexOf("eval=", StringComparison.Ordinal);
        string head = ei >= 0 ? spec[..ei] : spec;
        if (ei >= 0)
            o["eval"] = spec[(ei + 5)..];
        foreach (var part in head.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
                o[part[..eq].Trim()] = part[(eq + 1)..].Trim();
        }
        // a fresh profile like Chrome's headless one: localStorage starts empty and is not written (storage=1 keeps it)
        if (!(o.TryGetValue("storage", out var sto) && sto == "1"))
        {
            Storage.Persist = false;
            IDBFactory.persistent = false;
        }
        var h = new WebHarness(o);
        Current = h;
        bool trace = o.TryGetValue("trace", out var tr) && tr != "0";
        JsMath.randomSource = trace ? () => { h.RandomCalls++; h.TraceCall(); return h._rnd(); }
        : () => { h.RandomCalls++; return h._rnd(); };
        if (trace)
            h._traceFile = o.TryGetValue("traceFile", out var tf) ? tf : "vt_random_trace.json";
        if (o.TryGetValue("dump", out var df))
            h._dumpFile = df;
        MathUtils.uuidRandom = () => { h.UuidCalls++; return h._urnd(); };
        // dateNow=<epoch ms>: Date.now() on the virtual clock (vtime.js cfg.dateNow), for games seeding from the wall clock
        if (o.TryGetValue("dateNow", out var dn))
        {
            double baseMs = ParseNum(dn);
            JsDate.Clock = () => Math.Floor(baseMs + h.Now);
        }
        JsDate.PerfClock = () => h.Now;
        // the game's frame() (a renderer animation loop) is skipped while loading; the pause is applied before each run
        WebGLRenderer.LoopGate = () => !h.SkipLoops;
        JsTimers.BeforeAnimationFrame = h.PauseIfPlaying;
        THREE.JsPerformance.Clock = () => h.Now;
        int max = (int)ParseNum(o.TryGetValue("maxFrames", out var mf) ? mf : "6000");
        if (Environment.GetCommandLineArgs().Contains("--shot"))
            BdvEngine.Engine.CaptureGate = () =>
        {
            if (h._done && h._heldAfterDone >= h._hold)
                return true;
            if (h.Frame < max)
                return false;
            Console.Error.WriteLine($"[vt] gave up after {max} engine frames (clock started: {h._running}, mode: {h.Mode ?? "no window.game"}) — capturing now");
            return true;
        };
        Console.Error.WriteLine($"[vt] harness on: {string.Join(", ", o.Select(kv => kv.Key + "=" + kv.Value))}");
        return h;
    }

    // trace=1: Math.random call sites (top 3 TS frames) → a JSON histogram written at the settle point
    string? _traceFile;
    readonly Dictionary<string, int> _trace = new();
    void TraceCall()
    {
        var st = new System.Diagnostics.StackTrace(2, true);
        var parts = new List<string>();
        foreach (var f in st.GetFrames())
        {
            var file = f.GetFileName();
            if (file == null || !file.EndsWith(".ts"))
                continue;
            int i = file.IndexOf("/src/", StringComparison.Ordinal);
            parts.Add($"{f.GetMethod()?.Name} ({(i >= 0 ? file[i..] : file)}:{f.GetFileLineNumber()})");
            if (parts.Count == 3)
                break;
        }
        var k = string.Join(" < ", parts);
        _trace[k] = _trace.GetValueOrDefault(k) + 1;
        if (_seqOn && _seq.Count < 4000)
            _seq.Add(Frame + " " + k);   // ordered call sites after the eval (cf. vtime.js startSeq)
    }
    void WriteTrace()
    {
        if (_traceFile == null)
            return;
        var sb = new StringBuilder("[\n");
        foreach (var (k, v) in _trace.OrderByDescending(kv => kv.Value))
            sb.Append($" [\"{k.Replace("\\", "/").Replace("\"", "'")}\", {v}],\n");
        if (sb.Length > 2)
            sb.Length -= 2;
        sb.Append("\n]\n");
        File.WriteAllText(_traceFile, sb.ToString());
        File.WriteAllText(System.IO.Path.ChangeExtension(_traceFile, ".perframe.json"), "[" + string.Join(",", _perFrame) + "]");
        File.WriteAllText(System.IO.Path.ChangeExtension(_traceFile, ".seq.json"), "[" + string.Join(",\n", _seq.Select(x => "\"" + x.Replace("\\", "/").Replace("\"", "'") + "\"")) + "]");
        Console.Error.WriteLine($"[vt] Math.random trace → {_traceFile} (+ .perframe.json)");
    }

    string? _dumpFile;
    /// <summary>dump=FILE: the generated world (characters, objects) at the pause, like chrome_shots.mjs NR_DUMP=1.</summary>
    static void Dump(object world, string file)
    {
        static double F(double v) => JsMath.round(v * 1000) / 1000;
        static string N(double v) => JsNumber.ToString(v);
        static string S(object? v) => v == null ? "null" : "\"" + JsRt.ToStr(v).Replace("\"", "'") + "\"";
        var sb = new StringBuilder("{\"ch\":[");
        bool first = true;
        foreach (var c in JsDyn.Iterate(JsDyn.CallMethod(G(world, "chars"), "values")))
        {
            if (!first)
                sb.Append(',');
            first = false;
            var kind = G(c, "creature") ?? G(c, "species");
            sb.Append($"[{N(Num(c, "id"))},{S(kind)},{S(G(c, "name"))},{N(F(Num(c, "x")))},{N(F(Num(c, "z")))}]");
        }
        sb.Append("],\"ob\":[");
        first = true;
        foreach (var o in JsDyn.Iterate(JsDyn.CallMethod(G(world, "objects"), "values")))
        {
            if (!first)
                sb.Append(',');
            first = false;
            sb.Append($"[{N(Num(o, "id"))},{S(G(o, "kind"))},{N(Num(o, "tx"))},{N(Num(o, "ty"))},{N(F(Num(o, "ox")))},{N(F(Num(o, "oz")))}]");
        }
        sb.Append("]}");
        File.WriteAllText(file, sb.ToString());
        Console.Error.WriteLine($"[vt] world dump → {file}");
    }

    /// <summary>The page is in its measured state (<c>--bench</c>): <c>window.game.mode === 'playing'</c> when the page
    /// exposes a <c>game</c> (or one of the modes <c>--bench-ready station,bench</c> lists), else at once.</summary>
    public static bool PageReady()
    {
        // `--bench-ready __ready`: a page that announces its readiness (`window.__ready = true` once loaded — MALLEUS)
        if (Array.IndexOf(_readyModes, "__ready") >= 0)
            return JsExpando.TryGet(DOM.window, "__ready", out var rd) && JsRt.Truthy(rd);
        if (!JsExpando.TryGet(DOM.window, "game", out var g) || g == null || g is JsNull)
            return true;
        var m = G(g, "mode");
        return m == null || Array.IndexOf(_readyModes, JsRt.ToStr(m)) >= 0;
    }
    private static readonly string[] _readyModes = ReadyModes();
    private static string[] ReadyModes()
    {
        var a = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(a, "--bench-ready");
        return i >= 0 && i + 1 < a.Length ? a[i + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : new[] { "playing" };
    }

    object? Game => JsExpando.TryGet(DOM.window, "game", out var g) ? g : null;
    string? Mode => Game is { } g ? JsRt.ToStr(G(g, "mode")) : null;

    /// <summary>Start of an engine frame; returns true when the page's animation callbacks are held this frame.</summary>
    public bool FrameStart()
    {
        Frame++;
        if (_traceFile != null && !_done)
        {
            if (Frame > 1)
                _perFrame.Add(RandomCalls - _randAtFrame);
            _randAtFrame = RandomCalls;
        }
        if (_done)
        {
            _heldAfterDone++;
            Held++;
            if (_heldAfterDone >= _hold)
                Settle();
            return true;
        }
        if (!_running)
        {
            if (_start == "playing")
            {
                if (Mode == "playing")
                {
                    PauseIfPlaying();
                    _running = true;
                    Mark("clockStart");
                }
            }
            else
            {
                _running = true;
                Mark("clockStart");
            }
        }
        if (!_running)
            return false;   // loading frames run at now = 0
        BeforeTimers();   // (with vtimers=1 the host ran it before the frame's timers already: a no-op then)
        if (Advanced < Budget)
        {
            Advanced++;
            Now = Advanced * _step;
            if (_vaudio)
                BdvEngine.WebAudio.Internal.LiveOutput.PumpAll(Now / 1000.0);
            return false;
        }
        _done = true;
        if (_hold == 0)
            Settle();
        Mark("settled" + Advanced, probe: true);
        WriteTrace();
        Held++;
        return true;
    }

    /// <summary>What runs between two frames: the page's `__ready` check, the input / `eval` steps due at this frame, the
    /// spec's eval once the pre-frames ran, and the end probes once every frame ran. With <c>vtimers=1</c> the web host calls it
    /// before the frame's timers advance: the steps see the timer clock still at the frame just shown, as in Chrome under
    /// <c>--vtimers 1</c>, where Playwright's input and evaluate run between held frames — a setTimeout they start is timed
    /// from that frame, and the timers due at the next frame have not fired yet. Otherwise FrameStart runs it after the
    /// frame's timers (the page timers on the engine's frame clock).</summary>
    public void BeforeTimers()
    {
        if (_done || !_running)
            return;
        if (_readyBudget >= 0 && JsRt.Truthy(JsExpando.TryGet(DOM.window, "__ready", out var rdy) ? rdy : null))
        {
            Budget = Advanced + _readyBudget;
            _readyBudget = -1;
            _readyAt = Advanced;
            Mark("clockStart");
        }
        if (_inputs.Count > 0 && _readyBudget < 0 && _inputsAt != Advanced)
        {
            _inputsAt = Advanced;
            RunInputs();
        }
        if (Advanced < Budget)
            return;
        // the budget is done: run the eval (then the remaining frames)
        if (_eval != null && !_evalDone)
        {
            _evalDone = true;
            Mark("beforeEval");
            Eval(_eval);
            JsEventLoop.RunMicrotasks();
            Mark("afterEval");
            _seqOn = true;
            Budget = Advanced + _frames;
            return;
        }
        // end=<statement>: one more probe once every frame ran (`end=dbg.state()` — Chrome: chrome_page.mjs --eval)
        // (several probes: `end=a.b|c.d()` — a single `|` separates them; the spec's own separator is `;`)
        if (_end != null && !_endDone)
        {
            _endDone = true;
            foreach (var p in System.Text.RegularExpressions.Regex.Split(_end, @"(?<!\|)\|(?!\|)"))
                Eval(p);
        }
    }
    int _inputsAt = -1;

    /// <summary>The capture state chrome_page.mjs gives Chrome, once, at the start of the captured frame: finite CSS
    /// animations / transitions finished, infinite ones at t = 0, SMIL paused at 0 s.</summary>
    void Settle()
    {
        if (!_settle || _settled)
            return;
        _settled = true;
        DOM.settleAnimations();
    }
    bool _settled;

    /// <summary>Before animation callbacks: pause the game clock the first time the game is playing.</summary>
    public void PauseIfPlaying()
    {
        if (!_pause || _paused)
            return;
        if (Game is not { } g || Mode != "playing")
            return;
        try
        {
            var sim = G(g, "sim");
            var world = sim == null ? null : G(sim, "world");
            if (world == null)
                return;
            JsDyn.Set(G(world, "clock"), "speedIndex", 0.0);
            _paused = true;
            Mark("paused");
            if (_dumpFile != null)
                Dump(world, _dumpFile);
        }
        catch (Exception e) { Console.Error.WriteLine("[vt] pause failed: " + e.Message); }
    }

    /// <summary>The game's frame() (a renderer animation loop) is skipped while it is loading.</summary>
    public bool SkipLoops => _skipLoading && Mode == "loading";

    readonly List<string> _seq = new();
    bool _seqOn;
    readonly List<long> _perFrame = new();   // Math.random calls per engine frame (with trace=1, like vtime.js perFrameRandom)
    long _randAtFrame;

    void Mark(string name, bool probe = false)
    {
        var sb = new StringBuilder();
        sb.Append($"{{\"mark\":\"{name}\",\"frame\":{Frame},\"advanced\":{Advanced},\"now\":{Fmt(Now)},\"random\":{RandomCalls},\"uuid\":{UuidCalls}");
        if (probe)
            sb.Append(Probe());
        sb.Append('}');
        Console.Error.WriteLine("[vt] " + sb);
    }

    static string Fmt(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>The page state Chrome's sidecar records (chrome_shots.mjs PROBE): mode, camera, clock, world counts and the
    /// sim digest (FNV over the characters, as port_integration.ts / IntegrationSelfTest.StepHash).</summary>
    string Probe()
    {
        var g = Game;
        if (g == null)
            return "";
        var sb = new StringBuilder();
        try
        {
            sb.Append($",\"mode\":\"{Mode}\"");
            var map = G(g, "map");
            if (map != null)
            {
                var focus = G(map, "focus");
                sb.Append($",\"focus\":[{Fmt(Num(focus, "x"))},{Fmt(Num(focus, "y"))}],\"zoom\":{Fmt(Num(map, "zoom"))}");
            }
            var w = G(g, "world");
            if (w != null)
            {
                uint h = 2166136261;
                void Mix(double v)
                {
                    h ^= JsRt.ToUint32(v);
                    h = unchecked(h * 16777619);
                }
                int chars = 0, alive = 0;
                foreach (var c in JsDyn.Iterate(JsDyn.CallMethod(G(w, "chars"), "values")))
                {
                    chars++;
                    bool al = JsRt.Truthy(G(c, "alive"));
                    if (al)
                        alive++;
                    Mix(Num(c, "id"));
                    Mix(JsMath.round(Num(c, "x") * 1e6));
                    Mix(JsMath.round(Num(c, "z") * 1e6));
                    Mix(al ? 1 : 0);
                    var task = G(c, "task");
                    Mix(task != null ? Num(task, "i") + 1 : 0);
                    Mix(JsMath.round(Num(c, "hp") * 1e3));
                    var needs = G(c, "needs");
                    if (needs != null)
                        Mix(JsMath.round(Num(needs, "fullness") * 1e3));
                }
                Mix(Num(G(w, "objects"), "size"));
                Mix(Num(G(w, "logs"), "length"));
                Mix(Num(G(w, "structures"), "size"));
                var ck = G(w, "clock");
                sb.Append($",\"clock\":{{\"minutes\":{Fmt(Num(ck, "minutes"))},\"label\":\"{JsRt.ToStr(JsDyn.CallMethod(ck, "label"))}\",\"speedIndex\":{Fmt(Num(ck, "speedIndex"))}}}");
                sb.Append($",\"world\":{{\"chars\":{chars},\"alive\":{alive},\"objects\":{Fmt(Num(G(w, "objects"), "size"))},\"structures\":{Fmt(Num(G(w, "structures"), "size"))},\"logs\":{Fmt(Num(G(w, "logs"), "length"))},\"stepHash\":{h}}}");
            }
        }
        catch (Exception e) { sb.Append($",\"probeError\":\"{e.Message.Replace("\"", "'")}\""); }
        return sb.ToString();
    }

    static double Num(object? o, string k) => o == null ? double.NaN : JsRt.ToNumber(G(o, k));
    /// <summary>A member of a page object: its JS own properties, else a C# property / field (compiled class getters).</summary>
    static object? G(object? o, string k)
    {
        if (o == null)
            return null;
        if (o is JsNull)
            return null;
        var v = JsDyn.Get(o, k);
        if (v is JsNull)
            return null;
        if (v != null)
            return v;
        var t = o.GetType();
        var p = t.GetProperty(k, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        if (p != null && p.GetIndexParameters().Length == 0)
            return JsDyn.Box(p.GetValue(o));
        var f = t.GetField(k, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
        return f != null ? JsDyn.Box(f.GetValue(o)) : null;
    }

    /// <summary>The value at a page path (`__app.scene.hero.state`, `*` maps over arrays) as text (JSON for objects).</summary>
    public static string ProbePath(string st)
    {
        var path = st.Split('.');
        object? Walk(object? o, int i)
        {
            if (i >= path.Length)
                return o;
            if (path[i] == "*")
            {
                var list = new BdvEngine.Js.JsArray<object?>();
                if (o is System.Collections.IEnumerable en && o is not string)
                foreach (var x in en)
                    list.push(Walk(x, i + 1));
                return list;
            }
            if (o is IJsArray ja && int.TryParse(path[i], out var ix))
                return Walk(ix < ja.Count ? ja.GetBoxed(ix) : null, i + 1);
            return Walk(G(o, path[i]), i + 1);
        }
        var root = JsExpando.TryGet(DOM.window, path[0], out var rv) ? rv : G(DOM.window, path[0]);
        var r = Walk(root, 1);
        return r is IJsObject || r is System.Collections.IEnumerable && r is not string ? JsJson.stringify(r) : JsRt.ToStr(r);
    }

    // ── a tiny statement evaluator for the harness's eval strings ─────────────────────────────────

    /// <summary>Statements `a.b.c = literal`, `a.b.f(literal, …)` and path probes `a.b.*.c` (printed as JSON) against the page's globals (window expandos such as
    /// <c>game</c> / <c>dbg</c>, then <c>window</c> members).</summary>
    public static void Eval(string src)
    {
        foreach (var raw in SplitStatements(src))
        {
            var st = raw.Trim();
            if (st.Length == 0)
                continue;
            try
            {
                int eq = TopLevelIndex(st, '=');
                if (eq > 0 && st[eq + 1] != '=' && st[eq - 1] != '=' && st[eq - 1] != '!')
                {
                    var lhs = st[..eq].Trim();
                    // the target may be a chain with calls (`dbg.state().buildings.lighthouse.tier = 0`)
                    int dot = lhs.LastIndexOf('.');
                    object? target = lhs.Contains('(') && dot > 0 && SplitChain(lhs[..dot]) is { } tc ? WalkChain(tc) : Resolve(lhs.Split('.')[..^1]);
                    JsDyn.Set(target, lhs[(dot + 1)..], Literal(st[(eq + 1)..].Trim()));
                    continue;
                }
                int lp = st.IndexOf('(');
                // `__hit(x, y)`: the element chain under a point (what a click there reaches), for input debugging
                if (lp > 0 && st.EndsWith(')') && st[..lp].Trim() == "__hit")
                {
                    var a = SplitArgs(st[(lp + 1)..^1]).Select(Literal).ToArray();
                    var chain = new List<string>();
                    for (Node? n = DOM.document.elementFromPoint(JsRt.ToNumber(a[0]), JsRt.ToNumber(a[1])); n is Element el; n = n.parentNode)
                        chain.Add(el.tagName.ToLowerInvariant() + (el.id.Length > 0 ? "#" + el.id : "") + (el.className.Length > 0 ? "." + el.className.Replace(' ', '.') : ""));
                    Console.Error.WriteLine($"[vt] eval {st} → {string.Join(" < ", chain)}");
                    continue;
                }
                if (lp > 0 && st.EndsWith(')') && st[..lp].Trim().StartsWith("__") && !st[..lp].Contains('.') && InputBuiltin(st[..lp].Trim(), SplitArgs(st[(lp + 1)..^1]).Select(Literal).ToArray()))
                {
                    Console.Error.WriteLine($"[vt] eval {st}");
                    continue;
                }
                // a comparison `chain == literal|chain` (also ===, !=, !==): prints true / false (Chrome: the same JS expression)
                var cmp = System.Text.RegularExpressions.Regex.Match(st, @"^(?<a>.+?)\s*(?<op>===|!==|==|!=)\s*(?<b>.+)$");
                if (cmp.Success && TopLevelIndex(st, '=') == cmp.Groups["op"].Index + (cmp.Groups["op"].Value[0] == '!' ? 1 : 0))
                {
                    object? Side(string x)
                    {
                        var c = SplitChain(x.Trim());
                        return c != null && !IsLiteralText(x) ? WalkChain(c) : Literal(x);
                    }
                    var (av, bv) = (Side(cmp.Groups["a"].Value), Side(cmp.Groups["b"].Value));
                    bool eqv = cmp.Groups["op"].Value.Length == 3 ? BdvEngine.Js.Js.StrictEquals(av, bv) : BdvEngine.Js.Js.LooseEquals(av, bv);
                    Console.Error.WriteLine($"[vt] eval {st} → {(cmp.Groups["op"].Value[0] == '!' ? !eqv : eqv).ToString().ToLowerInvariant()}");
                    continue;
                }
                // a chain `a.b.f(literal, …).c.*.d`: a probe (printed as JSON; `*` maps over an array's elements, Chrome:
                // JSON.stringify(a.b.f(…).c.map(e => e.d))) or a call statement (`dbg.give('x', 3)`)
                if (SplitChain(st) is { } segs)
                {
                    var r = WalkChain(segs);
                    if (r is IJsPromise pr)
                    {
                        // an async call (`__audio.analyze(…)`): printed when it settles
                        var label = st;
                        pr.ThenUntyped(v => Console.Error.WriteLine($"[vt] eval {label} → (resolved) {(v is IJsObject ? JsJson.stringify(v) : JsRt.ToStr(v))}"),
                                       e => Console.Error.WriteLine($"[vt] eval {label} → (rejected) {JsRt.ToStr(e)}"));
                        continue;
                    }
                    // a canvas: its pixels saved as PNG (BDV_VT_PROBE_PNG, default vt_probe.png) — diff with Chrome's toDataURL()
                    var pc = r is HTMLCanvasElement hce ? hce._canvas : r as BdvEngine.Canvas2D;
                    if (pc != null)
                    {
                        var file = Environment.GetEnvironmentVariable("BDV_VT_PROBE_PNG") ?? "vt_probe.png";
                        pc.SavePng(file);
                        Console.Error.WriteLine($"[vt] eval {st} → canvas saved to {file}");
                        continue;
                    }
                    string txt;
                    try
                    {
                        txt = r is IJsObject || r is System.Collections.IEnumerable && r is not string ? JsJson.stringify(r) : JsRt.ToStr(r);
                    }
                    catch (Exception je) { txt = "<" + je.Message + ">"; }
                    Console.Error.WriteLine($"[vt] eval {st} → {txt}");
                    continue;
                }
                Console.WriteLine($"[vt] eval: cannot parse '{st}'");
            }
            catch (Exception e) { Console.Error.WriteLine($"[vt] eval '{st}' threw {e.GetType().Name}: {e.Message}"); }
        }
    }

    static object? Resolve(string[] path)
    {
        object? o = JsExpando.TryGet(DOM.window, path[0], out var v) ? v : G(DOM.window, path[0]);
        for (int i = 1; i < path.Length; i++)
            o = G(o, path[i]);
        return o;
    }

    static object? Literal(string s)
    {
        s = s.Trim();
        if (s == "true")
            return true;
        if (s == "false")
            return false;
        if (s == "null" || s == "undefined")
            return null;
        if (s.Length >= 2 && (s[0] == '\'' || s[0] == '"') && s[^1] == s[0])
            return s[1..^1];
        if (s.Length >= 2 && (s[0] == '{' || s[0] == '['))
            return JsJson.parse(s);   // a JSON argument (`{"sfx":["coin"]}`)
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
            return num;
        // a page value as an argument / assigned value (`game.buildings.addWork(game.buildings.list.0, 2, game.player)`)
        if (SplitChain(s) is { } chain)
            return WalkChain(chain);
        throw new FormatException($"not a literal or a page path: '{s}'");
    }

    static IEnumerable<string> SplitStatements(string s)
    {
        var cur = new StringBuilder();
        char q = '\0';
        int depth = 0;
        foreach (var ch in s)
        {
            if (q != '\0')
            {
                cur.Append(ch);
                if (ch == q)
                    q = '\0';
                continue;
            }
            if (ch == '\'' || ch == '"')
                q = ch;
            if (ch == '(')
                depth++;
            if (ch == ')')
                depth--;
            if (ch == ';' && depth == 0)
            {
                yield return cur.ToString();
                cur.Clear();
                continue;
            }
            cur.Append(ch);
        }
        if (cur.Length > 0)
            yield return cur.ToString();
    }
    /// <summary>Input through the OS-event path (the DOM sees trusted keydown / pointer events in the next frame, like
    /// Playwright's page.keyboard / page.mouse between Chrome's held frames): <c>__key('Escape')</c> (press + release),
    /// <c>__keydown('KeyX')</c>, <c>__keyup('KeyX')</c> (DOM <c>code</c> names or engine key names), <c>__click(x, y[, button])</c>,
    /// <c>__pointer(x, y, 'down' | 'up' | 'move'[, button])</c> in page coordinates.</summary>
    static bool InputBuiltin(string name, object?[] a)
    {
        double N(int i) => a.Length > i ? JsRt.ToNumber(a[i]) : 0;
        string S(int i) => a.Length > i ? JsRt.ToStr(a[i]) : "";
        switch (name)
        {
            case "__key":
                SimulatedInput.press(KeyOf(S(0)));
                break;
            case "__keydown":
                SimulatedInput.keyDown(KeyOf(S(0)));
                break;
            case "__keyup":
                SimulatedInput.keyUp(KeyOf(S(0)));
                break;
            case "__click":
                SimulatedInput.click(N(0), N(1), (int)N(2));
                break;
            case "__pointer":
                SimulatedInput.mouseMove(N(0), N(1));
                if (S(2) == "down")
                    SimulatedInput.mouseDown((int)N(3));
                else if (S(2) == "up")
                    SimulatedInput.mouseUp((int)N(3));
                break;
            default:
                return false;
        }
        // dispatched now, between the frames (Chrome runs the listeners of Playwright's trusted input while frames are held)
        DOM.Input.Process(DOM.document);
        JsEventLoop.RunMicrotasks();
        return true;
    }

    /// <summary>A key by DOM <c>code</c> (<c>KeyX</c>, <c>Digit1</c>, <c>ArrowLeft</c>, <c>Space</c>, <c>Escape</c>) or engine name.</summary>
    static BdvEngine.Key KeyOf(string code)
    {
        string n = code.StartsWith("Key") && code.Length == 4 ? code[3..] : code.StartsWith("Digit") && code.Length == 6 ? "Number" + code[5..]
            : code switch
            {
                "ArrowLeft" => "Left",
                "ArrowRight" => "Right",
                "ArrowUp" => "Up",
                "ArrowDown" => "Down",
                "Enter" => "Enter",
                "ShiftLeft" => "ShiftLeft",
                _ => code
            };
        return Enum.TryParse<BdvEngine.Key>(n, true, out var k) ? k : throw new ArgumentException("unknown key " + code);
    }

    static IEnumerable<string> SplitArgs(string s)
    {
        // top-level commas (not inside quotes, (), [] or {})
        var list = new List<string>();
        var cur = new StringBuilder();
        char q = '\0';
        int depth = 0;
        foreach (var ch in s)
        {
            if (q != '\0')
            {
                cur.Append(ch);
                if (ch == q)
                    q = '\0';
                continue;
            }
            if (ch == '\'' || ch == '"')
                q = ch;
            if (ch is '(' or '[' or '{')
                depth++;
            if (ch is ')' or ']' or '}')
                depth--;
            if (ch == ',' && depth == 0)
            {
                list.Add(cur.ToString());
                cur.Clear();
                continue;
            }
            cur.Append(ch);
        }
        if (cur.ToString().Trim().Length > 0 || list.Count > 0)
            list.Add(cur.ToString());
        return list;
    }
    static bool IsLiteralText(string s)
    {
        s = s.Trim();
        return s is "true" or "false" or "null" or "undefined" || s.Length >= 2 && (s[0] == '\'' || s[0] == '"') && s[^1] == s[0]
            || double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _) || s.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Splits `a.b(1, 'x').c.*.0` at its top-level dots into segments (`name`, `name(args)`, `*`, an index), or null
    /// when it is not such a chain.</summary>
    static List<(string name, object?[]? args)>? SplitChain(string s)
    {
        // `a.list[0].x` (the JS spelling Chrome's eval takes too) = `a.list.0.x`: a numeric index after a name / call
        s = System.Text.RegularExpressions.Regex.Replace(s, @"(?<=[\w$)\]])\[(\d+)\]", ".$1");
        var parts = new List<string>();
        var cur = new StringBuilder();
        char q = '\0';
        int depth = 0;
        foreach (var ch in s)
        {
            if (q != '\0')
            {
                cur.Append(ch);
                if (ch == q)
                    q = '\0';
                continue;
            }
            if (ch == '\'' || ch == '"')
                q = ch;
            if (ch is '(' or '[' or '{')
                depth++;
            if (ch is ')' or ']' or '}')
                depth--;
            if (ch == '.' && depth == 0)
            {
                parts.Add(cur.ToString());
                cur.Clear();
                continue;
            }
            cur.Append(ch);
        }
        parts.Add(cur.ToString());
        var list = new List<(string, object?[]?)>();
        foreach (var raw in parts)
        {
            var p = raw.Trim();
            var m = System.Text.RegularExpressions.Regex.Match(p, @"^([\w$]+|\*)(\((.*)\))?$", System.Text.RegularExpressions.RegexOptions.Singleline);
            if (!m.Success)
                return null;
            list.Add((m.Groups[1].Value, m.Groups[2].Success ? SplitArgs(m.Groups[3].Value).Select(Literal).ToArray() : null));
        }
        return list.Count > 0 && list[0].Item1 != "*" ? list : null;
    }

    static object? WalkChain(List<(string name, object?[]? args)> path)
    {
        object? Walk(object? o, int i)
        {
            if (i >= path.Count)
                return o;
            var (name, args) = path[i];
            if (name == "*")
            {
                var list = new BdvEngine.Js.JsArray<object?>();
                if (o is System.Collections.IEnumerable en && o is not string)
                foreach (var x in en)
                    list.push(Walk(x, i + 1));
                return list;
            }
            if (args != null)
                return Walk(JsDyn.CallMethod(o, name, args), i + 1);
            if (o is IJsArray ja && int.TryParse(name, out var ix))
                return Walk(ix < ja.Count ? ja.GetBoxed(ix) : null, i + 1);
            if (o is System.Collections.IDictionary dict && dict.Contains(name))
                return Walk(dict[name], i + 1);
            // a Map's entry by key (a probe convenience); its own members (`size`) when it has no such key
            if (o != null && o.GetType().IsGenericType && o.GetType().GetGenericTypeDefinition() == typeof(BdvEngine.Three.JsMap<,>) && JsRt.Truthy(JsDyn.CallMethod(o, "has", name)))
                return Walk(JsDyn.CallMethod(o, "get", name), i + 1);
            return Walk(G(o, name), i + 1);
        }
        var (n0, a0) = path[0];
        if (a0 != null)
            return Walk(JsDyn.CallMethod(DOM.window, n0, a0), 1);
        var root = JsExpando.TryGet(DOM.window, n0, out var rv) ? rv : G(DOM.window, n0);
        return Walk(root, 1);
    }

    static int TopLevelIndex(string s, char c)
    {
        char q = '\0';
        int depth = 0;
        for (int i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (q != '\0')
            {
                if (ch == q)
                    q = '\0';
                continue;
            }
            if (ch == '\'' || ch == '"')
                q = ch;
            else if (ch == '(')
                depth++;
            else if (ch == ')')
                depth--;
            else if (ch == c && depth == 0)
                return i;
        }
        return -1;
    }
}

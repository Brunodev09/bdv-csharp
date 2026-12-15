using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using BdvEngine.Rhi;

namespace BdvEngine.Dev;

/// <summary>
/// [rewind] The game's side of the Rewind debugging app (2026-12-11, the user: "When I pause the game through the app, it saves the
/// last 30s of gameplay and let me add comments in place by clicking the world space of the scene … copy an id … so it can get the
/// comments in the exact context it was left, with the right frame and the full 30s of gameplay of how to get there").
/// <para>While on (<c>BDV_REWIND="port=5599;dir=…;session=…"</c>, set by the app when it launches the game) the engine keeps, in
/// memory and without waiting on the GPU: the last <see cref="Secs"/> seconds of the picture (JPEG, <see cref="Width"/> wide,
/// <see cref="Fps"/> a second — <see cref="EndOfFrame"/>), every input event (<see cref="InputManager.RawInput"/>), and a game
/// snapshot (its save, through <see cref="IRewindGame"/>) every <see cref="SnapEvery"/> s.</para>
/// <para>PAUSE (the app's button, or F8 in the game): the game freezes, and a CAPTURE is written to
/// <c>dir/session/capture-id/</c>: frames/*.jpg + frames.csv (the last 30 s), pause.jpg (the paused frame, full size),
/// inputs.jsonl (every input since the snapshot), snapshot.json (the game state ≥ 30 s before), pause_state.json (the state at the
/// pause), capture.json (camera, window, the game's facts). While paused a click in the game window is PICKED (a ray from the
/// camera: the world point and what it hit) and sent to the app, which asks for the comment and sends the pins back to be drawn.
/// The app writes comments.json; the folder is what Claude reads (README.md at the root).</para>
/// <para>REPLAY (<c>BDV_REWIND_REPLAY=capture-dir[;mode=state|replay]</c>): load the pause state (or the snapshot and feed the
/// recorded inputs back), freeze at the moment and show the capture's pins — <see cref="Replay"/>.</para>
/// </summary>
public static partial class Rewind
{
    // ── configuration ──
    public static readonly bool Enabled;
    public static int Port = 5599;
    public static string Dir = "", Session = "";
    /// <summary>The game's name for a capture when the game has no hook of its own (BDV_REWIND "game=": the app passes the name
    /// it launched, e.g. a web game run by tsnet's runner, whose process is "dotnet").</summary>
    public static string GameName = "";
    public static double Fps = 15, Secs = 30, SnapEvery = 10;
    public static int Width = 960, Quality = 80;
    /// <summary>The game's side (snapshot, restore, freeze, pick, facts). Set by the game once its world is up.</summary>
    public static IRewindGame? Game;
    private static long _costTicks, _costFrames;   // the recorder's main-thread time (frames + readbacks), logged at each pause
    /// <summary>The game's hook, else the generic one (any BdvEngine game: Rewind.Generic.cs).</summary>
    private static IRewindGame G => Game ?? _generic;
    private static readonly GenericRewindGame _generic = new();
    internal static float WindowW => _winW;
    internal static float WindowH => _winH;
    public static bool Paused { get; private set; }
    public static string? CaptureId { get; private set; }
    public static string? CaptureDir { get; private set; }
    /// <summary>While paused, a left click in the window picks the world point under it (the app turns it into a comment).</summary>
    public static bool PickMode = true;

    private static bool _init;
    private static int _frame;
    private static readonly Stopwatch _clock = Stopwatch.StartNew();
    internal static double Now => _clock.Elapsed.TotalSeconds;
    private static double _lastSnap = -1e9, _pauseT;
    private static int _snapCount;
    private static int _pauseFrame;
    private static float _winW = 1600, _winH = 900;

    private readonly record struct InputRec(int Frame, double T, RawInputEvent E);
    private readonly record struct Snap(int Frame, double T, Task<string> Json);   // (the text is made on the thread pool)
    private static readonly List<InputRec> _inputs = new();
    private static readonly List<Snap> _snaps = new();

    static Rewind()
    {
        var spec = Environment.GetEnvironmentVariable("BDV_REWIND") ?? "";
        var replay = Environment.GetEnvironmentVariable("BDV_REWIND_REPLAY");
        if (string.IsNullOrWhiteSpace(spec) && string.IsNullOrWhiteSpace(replay))
            return;
        Enabled = true;
        if (!string.IsNullOrWhiteSpace(replay))
            _replayDir = ParseReplay(replay, out _replayMode);
        foreach (var part in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2)
                continue;
            string k = kv[0].Trim(), v = kv[1].Trim();
            var ci = CultureInfo.InvariantCulture;
            switch (k)
            {
                case "port": int.TryParse(v, out Port); break;
                case "dir": Dir = v; break;
                case "session": Session = v; break;
                case "game": GameName = v; break;
                case "fps": double.TryParse(v, NumberStyles.Float, ci, out Fps); break;
                case "secs": double.TryParse(v, NumberStyles.Float, ci, out Secs); break;
                case "snap": double.TryParse(v, NumberStyles.Float, ci, out SnapEvery); break;
                case "width": int.TryParse(v, out Width); break;
                case "quality": int.TryParse(v, out Quality); break;
            }
        }
        if (Dir.Length == 0)
            Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "dev", "bdv-mal", "rewind");
        if (Session.Length == 0)
            Session = $"{Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "game")}-{DateTime.Now:yyyyMMdd-HHmmss}";
        Fps = Math.Clamp(Fps, 1, 60);
        Secs = Math.Clamp(Secs, 5, 120);
    }

    private static void Init()
    {
        _init = true;
        Directory.CreateDirectory(SessionDir);
        InputManager.RawInput += OnInput;
        WebHooks.Rewind?.Start();   // (the frame's three.js renders: what a generic pick casts into)
        StartLink();
        _started = DateTime.Now.ToString("o");
        WriteSession();
        Console.WriteLine($"[rewind] on: the last {Secs:0} s at {Fps:0} fps, {Width} px wide; port {Port}; captures → {SessionDir}");
    }

    public static string SessionDir => Path.Combine(Dir, Session);

    private static string _started = "";
    private static bool _sessionNamed;

    /// <summary>session.json: who runs (written at start, and again once the game is ready, when a hook has named it —
    /// "game" is what the app lists the session under; before, a session with no capture showed the exe, e.g. "dotnet")</summary>
    private static void WriteSession()
    {
        File.WriteAllText(Path.Combine(SessionDir, "session.json"), new JsonObject
        {
            ["session"] = Session, ["game"] = G.Name, ["started"] = _started, ["pid"] = Environment.ProcessId,
            ["exe"] = Environment.ProcessPath, ["args"] = new JsonArray(Environment.GetCommandLineArgs().Skip(1).Select(a => (JsonNode?)a).ToArray()),
            ["cwd"] = Environment.CurrentDirectory, ["port"] = Port, ["secs"] = Secs, ["fps"] = Fps,
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>Engine, WebGPU frame end (after <see cref="FrameRec.EndOfFrame"/>): the app's commands, the picture, the snapshot.</summary>
    internal static void EndOfFrame(RhiGl rhi, GpuTexture bb)
    {
        if (!Enabled)
            return;
        if (!_init)
            Init();
        if (!_sessionNamed && G.Ready)
        {
            _sessionNamed = true;
            try { WriteSession(); } catch (Exception ex) { Console.WriteLine($"[rewind] session.json: {ex.Message}"); }
        }
        _frame++;
        PumpLink();
        for (int i = _when.Count - 1; i >= 0; i--)
        {
            var (until, then) = _when[i];
            bool due;
            try { due = until(); } catch { due = true; }
            if (!due)
                continue;
            _when.RemoveAt(i);
            try { then(); } catch (Exception ex) { Console.WriteLine($"[rewind] {ex.Message}"); }
        }
        ReplayTick();
        long c0 = Stopwatch.GetTimestamp();
        FreezeFrameTick(rhi, bb);
        FramesTick(rhi, bb);
        _costTicks += Stopwatch.GetTimestamp() - c0;
        _costFrames++;
        double now = Now;
        if (!Paused && Game is { Ready: true } g && now - _lastSnap >= SnapEvery)
        {
            _lastSnap = now;
            var sw = Stopwatch.StartNew();
            JsonNode? node = null;
            try { node = g.Snapshot(); } catch (Exception ex) { Console.WriteLine($"[rewind] snapshot failed: {ex.Message}"); }
            if (node != null)
            {
                double ms = sw.Elapsed.TotalMilliseconds;
                _snaps.Add(new Snap(_frame, now, Task.Run(() => node.ToJsonString())));
                if (++_snapCount <= 3 || ms > 12)
                    Console.WriteLine($"[rewind] snapshot: {ms:0.0} ms on the main thread");
            }
            // keep the newest one at least Secs old, and every newer one
            int keepFrom = _snaps.FindLastIndex(s => now - s.T >= Secs + 1);
            if (keepFrom > 0)
                _snaps.RemoveRange(0, keepFrom);
        }
        // inputs older than the oldest kept snapshot (or than the picture) go
        double oldest = Math.Min(_snaps.Count > 0 ? _snaps[0].T : now, now - Secs - 2);
        int drop = 0;
        while (drop < _inputs.Count && _inputs[drop].T < oldest - 1)
            drop++;
        if (drop > 0)
            _inputs.RemoveRange(0, drop);
    }

    private static readonly List<(Func<bool> Until, Action Then)> _when = new();
    /// <summary>Run <paramref name="then"/> on the main thread (at a frame's end) once <paramref name="until"/> is true.</summary>
    public static void When(Func<bool> until, Action then) => _when.Add((until, then));

    private static void OnInput(RawInputEvent e)
    {
        if (_replaying && !_replayInjecting)
            return;   // (during a replay the recorded input drives the game; the real device does not)
        if (Paused)
            return;   // (paused: nothing is recorded)
        _inputs.Add(new InputRec(_frame, Now, e));
    }

    /// <summary>InputManager, before a device event reaches the game (2026-12-11): F8 is Rewind's (the game never sees it), and
    /// while paused the game sees no device input at all; a left click there picks the world. (F8 and the picks run at the
    /// frame's end, as the app's commands: the frame is whole when it is captured.) True: the game does not get it.</summary>
    internal static bool FilterInput(RawInputEvent e)
    {
        if (!Enabled)
            return false;
        if (e.Kind is RawInputKind.KeyDown or RawInputKind.KeyUp && e.Key == Key.F8)
        {
            if (e.Kind == RawInputKind.KeyDown && !e.Repeat && !_replaying)
                _in.Enqueue(new JsonObject { ["cmd"] = "toggle", ["why"] = "F8" });
            return true;
        }
        if (!Paused)
            return false;
        if (e.Kind == RawInputKind.MouseDown && e.Button == MouseButton.Left && PickMode)
            _in.Enqueue(new JsonObject { ["cmd"] = "pickAt", ["x"] = e.X, ["y"] = e.Y });
        return e.Kind != RawInputKind.KeyUp && e.Kind != RawInputKind.MouseUp;   // (releases pass: nothing stays held)
    }

    // ── pause / resume ──

    /// <summary>Freeze the game and write the capture of the last <see cref="Secs"/> seconds.</summary>
    public static void Pause(string why = "app")
    {
        if (!Enabled || Paused)
            return;
        if (_costFrames > 0)
            Console.WriteLine($"[rewind] recording cost: {_costTicks * 1000.0 / Stopwatch.Frequency / _costFrames:0.00} ms per frame on the main thread ({_costFrames} frames)");
        _costTicks = _costFrames = 0;
        Paused = true;
        _pauseT = Now;
        _pauseFrame = _frame;
        _pins.Clear();
        _pending = null;
        _pendingScreen = null;
        JsonNode? pauseState = null;
        JsonObject facts = new();
        try { pauseState = Game?.Snapshot(); } catch (Exception ex) { Console.WriteLine($"[rewind] pause state failed: {ex.Message}"); }
        try { facts = G.Describe(); } catch (Exception ex) { facts["error"] = ex.Message; }
        try { G.Freeze(true); } catch (Exception ex) { Console.WriteLine($"[rewind] freeze failed: {ex.Message}"); }
        _freezeWant = Game == null;   // (generic: hold this frame on screen; a three.js / web game stops drawing while paused)
        CaptureId = $"{DateTime.Now:yyyyMMdd-HHmmss}-{Random.Shared.Next(0x10000):x4}";
        CaptureDir = Path.Combine(SessionDir, CaptureId);
        Directory.CreateDirectory(Path.Combine(CaptureDir, "frames"));
        _wantFull = Path.Combine(CaptureDir, "pause.jpg");
        _wantFullEv = "pauseShot";
        // what goes in the capture, copied now (the writing happens on a worker)
        var frames = FramesCopy(_pauseT - Secs);
        var snap = _snaps.LastOrDefault(s => _pauseT - s.T >= Secs);
        if (snap.Json == null && _snaps.Count > 0)
            snap = _snaps[0];
        var inputs = _inputs.Where(i => snap.Json == null || i.T >= snap.T).ToList();
        Vector3 camPos = default, camFwd = default;
        try { G.ViewProj(out _, out camPos, out camFwd); } catch { }
        var cap = new JsonObject
        {
            ["id"] = CaptureId, ["session"] = Session, ["game"] = G.Name, ["restore"] = Game != null,
            ["why"] = why, ["pausedAt"] = DateTime.Now.ToString("o"), ["frame"] = _pauseFrame, ["t"] = Math.Round(_pauseT, 3),
            ["window"] = new JsonObject { ["w"] = _winW, ["h"] = _winH },
            ["camera"] = new JsonObject { ["pos"] = V(camPos), ["fwd"] = V(camFwd) },
            ["video"] = new JsonObject
            {
                ["dir"] = "frames", ["count"] = frames.Count, ["fps"] = Fps,
                ["from"] = frames.Count > 0 ? Math.Round(frames[0].T - _pauseT, 2) : 0, ["csv"] = "frames.csv",
            },
            ["pause"] = "pause.jpg",
            ["snapshot"] = snap.Json == null ? null : new JsonObject { ["file"] = "snapshot.json", ["t"] = Math.Round(snap.T - _pauseT, 2), ["frame"] = snap.Frame },
            ["pauseState"] = pauseState == null ? null : "pause_state.json",
            ["inputs"] = new JsonObject { ["file"] = "inputs.jsonl", ["count"] = inputs.Count, ["from"] = snap.Json == null ? null : Math.Round(snap.T - _pauseT, 2) },
            ["comments"] = "comments.json",
            ["facts"] = facts,
        };
        string dir = CaptureDir, id = CaptureId;
        double t0 = _pauseT;
        Send(new JsonObject { ["ev"] = "pausing", ["capture"] = id, ["dir"] = dir });
        Console.WriteLine($"[rewind] paused ({why}): capture {id} — {frames.Count} frames, {inputs.Count} inputs, snapshot {(snap.Json == null ? "none" : $"{t0 - snap.T:0.0} s before")}");
        Task.Run(() =>
        {
            try
            {
                using (var csv = new StreamWriter(Path.Combine(dir, "frames.csv")))
                {
                    csv.WriteLine("i,frame,t_rel,file");
                    for (int i = 0; i < frames.Count; i++)
                    {
                        string f = $"f{i + 1:0000}.jpg";
                        File.WriteAllBytes(Path.Combine(dir, "frames", f), frames[i].Jpeg);
                        csv.WriteLine($"{i + 1},{frames[i].Frame},{(frames[i].T - t0).ToString("F3", CultureInfo.InvariantCulture)},frames/{f}");
                    }
                }
                using (var w = new StreamWriter(Path.Combine(dir, "inputs.jsonl")))
                    foreach (var i in inputs)
                        w.WriteLine(InputJson(i, t0));
                if (snap.Json != null)
                    File.WriteAllText(Path.Combine(dir, "snapshot.json"), snap.Json.Result);
                if (pauseState != null)
                    File.WriteAllText(Path.Combine(dir, "pause_state.json"), pauseState.ToJsonString());
                File.WriteAllText(Path.Combine(dir, "capture.json"), cap.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                Send(new JsonObject { ["ev"] = "captured", ["capture"] = id, ["dir"] = dir, ["frames"] = frames.Count });
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[rewind] writing the capture failed: {ex.Message}");
                Send(new JsonObject { ["ev"] = "error", ["message"] = ex.Message });
            }
        });
    }

    public static void Resume()
    {
        if (!Paused)
            return;
        Paused = false;
        _pending = null;
        _pendingScreen = null;
        try { G.Freeze(false); } catch (Exception ex) { Console.WriteLine($"[rewind] unfreeze failed: {ex.Message}"); }
        _freezeWant = _frozenShown = false;
        Send(new JsonObject { ["ev"] = "resumed", ["capture"] = CaptureId });
        Console.WriteLine("[rewind] resumed");
    }

    // ── picking ──

    private static void PickAt(float mx, float my)
    {
        Vector3 camPos = default, dir = default;
        Matrix4x4 inv = default;
        bool cam = false;
        try { cam = G.ViewProj(out var vp, out camPos, out _) && Matrix4x4.Invert(vp, out inv); } catch { }
        if (cam)
        {
            float nx = mx / _winW * 2 - 1, ny = 1 - my / _winH * 2;
            dir = Vector3.Normalize(Unproject(inv, nx, ny, 0.75f) - Unproject(inv, nx, ny, 0.25f));
        }
        if (Game != null && !cam)
            return;
        RewindPick pick;
        try { pick = Game != null ? Game.Pick(camPos, dir) : _generic.PickScreen(mx, my, _winW, _winH); }
        catch (Exception ex) { pick = new RewindPick { What = "error: " + ex.Message }; }
        _pending = pick.Point;
        _pendingScreen = new Vector2(mx / _winW, my / _winH);
        var o = new JsonObject
        {
            ["ev"] = "pick", ["capture"] = CaptureId, ["x"] = Math.Round(mx / _winW, 4), ["y"] = Math.Round(my / _winH, 4),
            ["world"] = pick.Point is { } p ? V(p) : null, ["normal"] = pick.Normal is { } n ? V(n) : null,
            ["dist"] = Math.Round(pick.Distance, 2), ["what"] = pick.What, ["id"] = pick.Id,
            ["camera"] = new JsonObject { ["pos"] = V(camPos), ["fwd"] = V(dir) },
        };
        if (pick.Extra.Count > 0)
            o["extra"] = JsonNode.Parse(JsonSerializer.Serialize(pick.Extra));
        Send(o);
        Console.WriteLine($"[rewind] pick at ({mx:0},{my:0}): {pick.What ?? "nothing"} {(pick.Point is { } q ? $"({q.X:0.0}, {q.Y:0.0}, {q.Z:0.0})" : "")}");
    }

    private static Vector3 Unproject(Matrix4x4 inv, float x, float y, float z)
    {
        var v = Vector4.Transform(new Vector4(x, y, z, 1), inv);
        return new Vector3(v.X, v.Y, v.Z) / v.W;
    }

    public static JsonArray V(Vector3 v) => new(Math.Round(v.X, 3), Math.Round(v.Y, 3), Math.Round(v.Z, 3));

    private static string InputJson(InputRec i, double t0)
    {
        var e = i.E;
        var o = new JsonObject { ["t"] = Math.Round(i.T - t0, 4), ["f"] = i.Frame, ["k"] = e.Kind.ToString() };
        switch (e.Kind)
        {
            case RawInputKind.KeyDown or RawInputKind.KeyUp: o["key"] = e.Key.ToString(); if (e.Repeat) o["rep"] = true; break;
            case RawInputKind.Char: o["ch"] = e.Char; break;
            case RawInputKind.MouseDown or RawInputKind.MouseUp: o["btn"] = e.Button.ToString(); o["x"] = e.X; o["y"] = e.Y; break;
            case RawInputKind.MouseMove: o["x"] = e.X; o["y"] = e.Y; if (e.Dx != 0 || e.Dy != 0) { o["dx"] = e.Dx; o["dy"] = e.Dy; } break;
            case RawInputKind.Wheel: o["dx"] = e.Dx; o["dy"] = e.Dy; break;
        }
        return o.ToJsonString();
    }
}

/// <summary>[rewind] What the game gives the Rewind capture (MALLEUS: Malleus/Dev/RewindHooks.cs).</summary>
public interface IRewindGame
{
    string Name { get; }
    /// <summary>The world is up and in play (snapshots and picks make sense).</summary>
    bool Ready { get; }
    /// <summary>The game's state now, as its save (a JSON tree independent of the live state: it is turned into text on the
    /// thread pool), or null. Main thread, every <see cref="Rewind.SnapEvery"/> s: keep it cheap.</summary>
    JsonNode? Snapshot();
    /// <summary>Load a <see cref="Snapshot"/> in place (replay); <paramref name="done"/> once it is in play.</summary>
    void Restore(string json, Action? done);
    /// <summary>Freeze the game for the capture (sim, clock, controls), and free the pointer — or let it go on.</summary>
    void Freeze(bool on);
    /// <summary>The frame's view-projection (row vectors, System.Numerics) and camera; false when there is none.</summary>
    bool ViewProj(out Matrix4x4 viewProj, out Vector3 camPos, out Vector3 camFwd);
    /// <summary>What a ray from the camera hits: the world point, and the thing there (a person, a building, the ground …).</summary>
    RewindPick Pick(Vector3 origin, Vector3 dir);
    /// <summary>Facts for the capture: the clock, the player, the mode, the weather, what is near …</summary>
    JsonObject Describe();
}

public sealed class RewindPick
{
    public Vector3? Point, Normal;
    public string? What, Id;
    public double Distance;
    public Dictionary<string, object?> Extra = new();
}

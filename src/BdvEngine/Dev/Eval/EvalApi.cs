using System.Numerics;
using Silk.NET.Input;

namespace BdvEngine.Dev;

/// <summary>
/// What every C# console snippet has in scope (imported with <c>using static</c>; docs/native/console.md "In a snippet"):
/// the running game (<see cref="world"/>, <see cref="scene"/>, <see cref="camera"/>, <see cref="dbg"/>), frame-aware waits
/// (<see cref="Frames"/>, <see cref="Seconds"/>, <see cref="Until"/>), input that drives the game the way a player does
/// (<see cref="Hold(Key, double)"/>, <see cref="Turn"/>, <see cref="WalkTo"/>, <see cref="Click(MouseButton)"/>…), time control
/// (<see cref="Pause"/>, <see cref="Step"/>, <see cref="Time.Scale"/>) and screenshots (<see cref="Shot"/>). Everything runs
/// on the game's main thread; the waits are game frames and game seconds.
/// </summary>
public static class EvalApi
{
    /// <summary>[malleus-treebug] The engine's main-thread synchronization context (what evals run under): an <c>await</c> that
    /// captured it resumes on the main thread, at the next pump. Game-side async code that is not an eval (a test harness, a
    /// scripted sequence) installs it before its first await — engine GPU objects must be created on the main thread, and a
    /// continuation left on the thread pool (after awaiting a task completed by a worker) drives the game off it.</summary>
    public static SynchronizationContext MainContext => EvalSyncContext.Free;

    // ═════════════════════════════════════════════════════════════════════
    //  the game
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The running engine.</summary>
    public static Engine engine => Engine.Current ?? throw new InvalidOperationException("no engine is running in this process yet");
    /// <summary>The running world (scene + camera + environment).</summary>
    public static World world => engine.World;
    public static Scene scene => world.Scene;
    public static Camera camera => world.Camera;
    public static Game game => engine.Game;
    /// <summary>The game's debug surface (<see cref="Dbg"/>). Once the game exposes names, evals see a typed view instead.</summary>
    public static DbgRoot dbg => DbgRoot.Instance;
    /// <summary>Cancelled when this eval times out (pass it to long-running calls).</summary>
    public static CancellationToken ct => EvalService.Current?.Cancel.Token ?? CancellationToken.None;

    /// <summary>A node by path (<c>"level/door_3"</c>, as the editor shows it), else the first node with that name anywhere.</summary>
    public static SimObject? Find(string pathOrName)
    {
        var n = Editor.NodePaths.Find(world, pathOrName);
        if (n != null)
            return n;
        return FindByName(scene.Root, pathOrName) ?? FindByName(scene.Overlay, pathOrName);
    }

    /// <summary>Every node in the scene that matches.</summary>
    public static List<SimObject> FindAll(Func<SimObject, bool> match)
    {
        var list = new List<SimObject>();
        var stack = new Stack<SimObject>();
        stack.Push(scene.Overlay);
        stack.Push(scene.Root);
        while (stack.Count > 0)
        {
            var o = stack.Pop();
            if (match(o))
                list.Add(o);
            for (int i = o.Children.Count - 1; i >= 0; i--)
                stack.Push(o.Children[i]);
        }
        return list;
    }

    /// <summary>The first component (or behaviour) of type <typeparamref name="T"/> in the scene.</summary>
    public static T? Find<T>() where T : class
    {
        foreach (var o in FindAll(_ => true))
        {
            foreach (var c in o.Components)
            if (c is T t)
                return t;
            foreach (var b in o.Behaviors)
            if (b is T t)
                return t;
        }
        return null;
    }

    private static SimObject? FindByName(SimObject o, string name)
    {
        if (o.Name == name)
            return o;
        foreach (var c in o.Children)
        if (FindByName(c, name) is { } hit)
            return hit;
        return null;
    }

    /// <summary>Add a line to this eval's reply (<c>"log"</c>) and print it. Objects are shown as the console's JSON.</summary>
    public static void Log(object? value)
    {
        string s = value as string ?? EvalJson.Serialize(value, 3, 50);
        var job = EvalService.Current;
        if (job != null)
            (job.Log ??= new()).Add(s);
        Console.WriteLine("[eval] " + s);
    }

    /// <summary>A value as the console's JSON text (depth, items, private members).</summary>
    public static string Json(object? value, int depth = 4, int items = 100, bool privates = false) => EvalJson.Serialize(value, depth, items, privates);

    /// <summary>A value's JSON with its private fields and properties too (the eval's reply shows it as JSON).</summary>
    public static System.Text.Json.Nodes.JsonNode? Inspect(object? value, int depth = 2)
        => System.Text.Json.Nodes.JsonNode.Parse(EvalJson.Serialize(value, depth, 100, privates: true));

    /// <summary>The members of an object's type with their signatures (private ones too).</summary>
    public static string Members(object value) => string.Join("\n", Dbg.MemberLines(value as Type ?? value.GetType()));

    // ═════════════════════════════════════════════════════════════════════
    //  waiting
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Resume after <paramref name="n"/> more frames have been rendered.</summary>
    public static Task Frames(int n = 1) => EvalWaits.Frames(n);

    /// <summary>Resume after <paramref name="seconds"/> of game time (<see cref="Time.Total"/>): paused time does not count, a
    /// time scale stretches it, a headless host steps the frames as fast as it can.</summary>
    public static Task Seconds(double seconds) => EvalWaits.Seconds(seconds);

    /// <summary>Resume once <paramref name="condition"/> is true (checked at the start of every frame). Throws
    /// <see cref="TimeoutException"/> after <paramref name="timeoutSeconds"/> of real time (0 = only the eval's own timeout).</summary>
    public static Task Until(Func<bool> condition, double timeoutSeconds = 10, string? what = null)
        => EvalWaits.Until(condition, timeoutSeconds, gameTime: false, what);

    /// <summary><see cref="Until"/> with the limit in game seconds.</summary>
    public static Task UntilGameTime(Func<bool> condition, double gameSeconds, string? what = null)
        => EvalWaits.Until(condition, gameSeconds, gameTime: true, what);

    // ═════════════════════════════════════════════════════════════════════
    //  time
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Stop game time (<see cref="Time.Paused"/>): frames still render, nothing updates.</summary>
    public static object Pause()
    {
        Time.Paused = true;
        return TimeState();
    }
    public static object Resume()
    {
        Time.Paused = false;
        return TimeState();
    }

    /// <summary>Run <paramref name="ticks"/> game ticks (also while paused); the task completes once they ran.</summary>
    public static async Task<object> Step(int ticks = 1)
    {
        long target = Time.Ticks + ticks;
        Time.Step(ticks);
        await EvalWaits.Until(() => Time.Ticks >= target, 30, gameTime: false, $"{ticks} game tick(s) to run");
        return TimeState();
    }

    /// <summary><see cref="Time.Scale"/> (1 = normal, 0.5 = half speed).</summary>
    public static float TimeScale
    {
        get => Time.Scale; set => Time.Scale = Math.Max(0, value);
    }

    /// <summary>The clock: paused, scale, game time, last delta, frames rendered, game ticks.</summary>
    public static object TimeState() => new { paused = Time.Paused, scale = Time.Scale, total = Time.Total, delta = Time.Delta, frame = Engine.FramesRendered, ticks = Time.Ticks };

    // ═════════════════════════════════════════════════════════════════════
    //  input (VirtualInput: the game sees it like a real device)
    // ═════════════════════════════════════════════════════════════════════

    public const MouseButton LeftButton = MouseButton.Left, RightButton = MouseButton.Right, MiddleButton = MouseButton.Middle;

    public static void KeyDown(params Key[] keys)
    {
        foreach (var k in keys)
            VirtualInput.KeyDown(k);
    }
    public static void KeyUp(params Key[] keys)
    {
        foreach (var k in keys)
            VirtualInput.KeyUp(k);
    }

    /// <summary>Press a key: down now, up after <paramref name="frames"/> frames (the game sees it held and pressed).</summary>
    public static async Task Press(Key key, int frames = 1)
    {
        VirtualInput.KeyDown(key);
        try
        {
            await Frames(Math.Max(1, frames));
        }
        finally { VirtualInput.KeyUp(key); }
    }

    /// <summary>Hold a key for <paramref name="seconds"/> of game time: <c>await Hold(Key.W, 2)</c> walks for two seconds.</summary>
    public static Task Hold(Key key, double seconds) => Hold(new[] { key }, seconds);

    /// <summary>Hold several keys together (<c>W</c> + <c>ShiftLeft</c> to run).</summary>
    public static async Task Hold(Key[] keys, double seconds)
    {
        foreach (var k in keys)
            VirtualInput.KeyDown(k);
        try
        {
            await Seconds(seconds);
        }
        finally { foreach (var k in keys) VirtualInput.KeyUp(k); }
    }

    /// <summary>Hold a key for a number of frames.</summary>
    public static async Task HoldFrames(Key key, int frames)
    {
        VirtualInput.KeyDown(key);
        try
        {
            await Frames(frames);
        }
        finally { VirtualInput.KeyUp(key); }
    }

    /// <summary>Relative mouse motion in pixels (mouse look): the game reads it from <see cref="InputManager.MouseDelta"/> in its
    /// next update.</summary>
    public static void Look(float dx, float dy = 0) => VirtualInput.Look(dx, dy);

    /// <summary>The pointer to (x, y) of the game's viewport.</summary>
    public static void MouseMove(float x, float y) => VirtualInput.MouseMove(x, y);
    public static void MouseDown(MouseButton button = MouseButton.Left) => VirtualInput.ButtonDown(button);
    public static void MouseUp(MouseButton button = MouseButton.Left) => VirtualInput.ButtonUp(button);

    /// <summary>Press and release a button (one frame apart) where the pointer is.</summary>
    public static async Task Click(MouseButton button = MouseButton.Left)
    {
        VirtualInput.ButtonDown(button);
        try
        {
            await Frames(1);
        }
        finally { VirtualInput.ButtonUp(button); }
    }

    /// <summary>Move the pointer to (x, y), then <see cref="Click(MouseButton)"/>.</summary>
    public static Task Click(float x, float y, MouseButton button = MouseButton.Left)
    {
        VirtualInput.MouseMove(x, y);
        return Click(button);
    }

    /// <summary>Wheel notches (+ = up / away).</summary>
    public static void Wheel(float dy, float dx = 0) => VirtualInput.Wheel(dy, dx);

    /// <summary>Type characters into whatever reads text (<see cref="InputManager.ConsumeTypedString"/>, focused fields).</summary>
    public static void TypeText(string text) => VirtualInput.Text(text);

    /// <summary>An <see cref="InputScript"/>: <c>await Act("hold W 2s; turn 30; press Space")</c>.</summary>
    public static Task<object?> Act(string script) => InputScript.RunAsync(script);

    // ── looking around: closed loops on the camera, through mouse look, like a player's hand ──

    /// <summary>The camera's heading in degrees: 0 = looking down -Z, + = turned right (clockwise seen from above).</summary>
    public static float CameraYaw
    {
        get
        {
            var f = Forward();
            return MathF.Atan2(f.X, -f.Z) * 180f / MathF.PI;
        }
    }
    /// <summary>The camera's pitch in degrees (+ = up).</summary>
    public static float CameraPitch
    {
        get
        {
            var f = Forward();
            return MathF.Asin(Math.Clamp(f.Y, -1f, 1f)) * 180f / MathF.PI;
        }
    }

    private static Vector3 Forward()
    {
        var c = camera;
        var f = c.Target - c.Position;
        return f.LengthSquared() > 1e-12f ? Vector3.Normalize(f) : -Vector3.UnitZ;
    }

    private static float s_pxPerDegYaw, s_pxPerDegPitch;   // learned from the game's response to mouse look (this run)
    private static float s_probedYaw, s_probedPitch;       // what the probe measured: the refinements stay within 2× of it

    /// <summary>Turn the camera by <paramref name="yawDegrees"/> (+ = right) and <paramref name="pitchDegrees"/> (+ = up)
    /// through mouse look: it measures how far the game turns per pixel, then moves the "mouse" a few degrees per frame until
    /// the camera points where asked (±0.25°). Returns the yaw turned. Works with any game that turns its camera from
    /// <see cref="InputManager.MouseDelta"/>.</summary>
    public static async Task<float> Turn(float yawDegrees, float pitchDegrees = 0, float maxDegreesPerFrame = 6)
    {
        float yaw0 = CameraYaw, pitch0 = CameraPitch;
        float turnedYaw = 0, turnedPitch = 0, lastYaw = yaw0, lastPitch = pitch0;
        if (MathF.Abs(yawDegrees) > 0.01f && s_pxPerDegYaw == 0)
            s_pxPerDegYaw = s_probedYaw = await Probe(true);
        if (MathF.Abs(pitchDegrees) > 0.01f && s_pxPerDegPitch == 0)
            s_pxPerDegPitch = s_probedPitch = await Probe(false);
        // the probes turned the camera a little: measure from where it is now
        turnedYaw = MathX.DeltaAngle(yaw0 * MathF.PI / 180f, CameraYaw * MathF.PI / 180f) * 180f / MathF.PI;
        turnedPitch = CameraPitch - pitch0;
        lastYaw = CameraYaw;
        lastPitch = CameraPitch;
        for (int i = 0; i < 2000; i++)
        {
            float ey = yawDegrees - turnedYaw, ep = pitchDegrees - turnedPitch;
            if (MathF.Abs(ey) <= 0.25f && MathF.Abs(ep) <= 0.25f)
                break;
            float sy = Math.Clamp(ey, -maxDegreesPerFrame, maxDegreesPerFrame), sp = Math.Clamp(ep, -maxDegreesPerFrame, maxDegreesPerFrame);
            float dx = MathF.Abs(ey) > 0.25f ? sy * s_pxPerDegYaw : 0, dy = MathF.Abs(ep) > 0.25f ? sp * s_pxPerDegPitch : 0;
            VirtualInput.Look(dx, dy);
            await Frames(1);
            float cy = CameraYaw, cp = CameraPitch;
            float gotYaw = MathX.DeltaAngle(lastYaw * MathF.PI / 180f, cy * MathF.PI / 180f) * 180f / MathF.PI, gotPitch = cp - lastPitch;
            turnedYaw += gotYaw;
            turnedPitch += gotPitch;
            lastYaw = cy;
            lastPitch = cp;
            // refine the estimate from what this step did (camera smoothing, acceleration) — only from a step the mouse plausibly
            // made: the same direction, within 4× of the estimate. (2026-11-22: when something else turned the camera in that frame
            // — a game's own pull on the view, or the view locked while the camera moved — one reading flipped the sign, the next
            // ones multiplied it, and in a second the estimate was ±Infinity: the next look sent infinite mouse motion, the game's
            // yaw became NaN and with it the player's place.)
            if (dx != 0 && MathF.Abs(gotYaw) > 0.05f)
                s_pxPerDegYaw = Refined(s_pxPerDegYaw, dx / gotYaw, s_probedYaw);
            if (dy != 0 && MathF.Abs(gotPitch) > 0.05f)
                s_pxPerDegPitch = Refined(s_pxPerDegPitch, dy / gotPitch, s_probedPitch);
            if (MathF.Abs(gotPitch) < 0.01f && dy != 0 && MathF.Abs(ep) > 0.25f && MathF.Abs(CameraPitch) > 85)
                pitchDegrees = turnedPitch;   // at the pitch limit
        }
        return turnedYaw;
    }

    // (and every reading within 2× of what the probe measured: readings each a little larger than the last still walked it up
    // tenfold while a game's scene held the view and turned the camera itself — the walk then overshot every corner)
    private static float Refined(float est, float seen, float probed) =>
        probed != 0 && float.IsFinite(seen) && MathF.Sign(seen) == MathF.Sign(probed) && MathF.Abs(seen) > MathF.Abs(probed) * 0.5f && MathF.Abs(seen) < MathF.Abs(probed) * 2
            ? est * 0.5f + seen * 0.5f : est;

    /// <summary>How many pixels of mouse motion turn the camera one degree (sign included): move, wait a frame, measure.</summary>
    private static async Task<float> Probe(bool yaw)
    {
        foreach (float px in new[] { 8f, 32f, 128f })
        {
            float before = yaw ? CameraYaw : CameraPitch;
            VirtualInput.Look(yaw ? px : 0, yaw ? 0 : -px);
            await Frames(1);
            float after = yaw ? CameraYaw : CameraPitch;
            float got = yaw ? MathX.DeltaAngle(before * MathF.PI / 180f, after * MathF.PI / 180f) * 180f / MathF.PI : after - before;
            if (MathF.Abs(got) > 0.02f)
                return (yaw ? px : -px) / got;
        }
        throw new InvalidOperationException("the camera did not turn in response to mouse look: does the game turn its camera from " +
            "InputManager.MouseDelta (and is its look enabled — some games only look while the pointer is locked)?");
    }

    /// <summary>The result of <see cref="WalkTo"/>.</summary>
    public readonly record struct WalkResult(bool Reached, bool Blocked, float Distance, Vector3 Position, double Seconds)
    {
        public override string ToString() => Reached ? $"reached ({Distance:0.00} m away) in {Seconds:0.0} s"
            : Blocked ? $"blocked at ({Position.X:0.00}, {Position.Z:0.00}), {Distance:0.00} m short, after {Seconds:0.0} s"
            : $"timed out {Distance:0.00} m short at ({Position.X:0.00}, {Position.Z:0.00})";
    }

    /// <summary>Walk like a player: hold <paramref name="forward"/> (W) and steer with mouse look until the player is within
    /// <paramref name="within"/> metres of <paramref name="target"/> (x/z). Colliders apply — walking into a wall stops there
    /// (the result says <c>Blocked</c> when the player has not moved for a second of game time). <paramref name="position"/>:
    /// where the player is (default: the camera, i.e. a first-person game).</summary>
    public static async Task<WalkResult> WalkTo(Vector3 target, float within = 0.5f, double timeoutSeconds = 30, Key forward = Key.W, Func<Vector3>? position = null)
    {
        position ??= () => camera.Position;
        double t0 = Time.Total;
        if (s_pxPerDegYaw == 0)
            s_pxPerDegYaw = s_probedYaw = await Probe(true);
        var lastMoved = position();
        double lastMovedAt = Time.Total;
        VirtualInput.KeyDown(forward);
        try
        {
            while (true)
            {
                var p = position();
                var d = new Vector2(target.X - p.X, target.Z - p.Z);
                float dist = d.Length();
                if (dist <= within)
                    return new WalkResult(true, false, dist, p, Time.Total - t0);
                if (Time.Total - t0 > timeoutSeconds)
                    return new WalkResult(false, false, dist, p, Time.Total - t0);
                if (Vector2.Distance(new Vector2(p.X, p.Z), new Vector2(lastMoved.X, lastMoved.Z)) > 0.05f)
                {
                    lastMoved = p;
                    lastMovedAt = Time.Total;
                }
                else if (Time.Total - lastMovedAt > 1.0)
                    return new WalkResult(false, true, dist, p, Time.Total - t0);
                float want = MathF.Atan2(d.X, -d.Y) * 180f / MathF.PI;
                float err = MathX.DeltaAngle(CameraYaw * MathF.PI / 180f, want * MathF.PI / 180f) * 180f / MathF.PI;
                if (MathF.Abs(err) > 1f)
                    VirtualInput.Look(Math.Clamp(err, -8f, 8f) * s_pxPerDegYaw, 0);
                await Frames(1);
            }
        }
        finally { VirtualInput.KeyUp(forward); }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  screenshots
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>Save the next rendered frame as a PNG (an absolute path; relative ones resolve against the working directory).
    /// <paramref name="width"/> / <paramref name="height"/>: the PNG's size (0 = the frame's; one of them 0 keeps the aspect).</summary>
    public static Task<FrameCapture.Result> Shot(string path, int width = 0, int height = 0) => FrameCapture.Request(Path.GetFullPath(path), width, height);

    // ═════════════════════════════════════════════════════════════════════
    //  help
    // ═════════════════════════════════════════════════════════════════════

    public static string help() => Dbg.Help() + "\n\n" + ApiHelp;
    public static string Help() => help();

    internal const string ApiHelp = """
        In every snippet (EvalApi, docs/native/console.md):
          world scene camera game engine dbg ct          the running game; dbg = what the game exposed (Dbg.Expose)
          Find("path or name")  Find<T>()  FindAll(n => …)  Log(x)  Json(x, depth)  Inspect(x)  Members(x)
          await Frames(n)  await Seconds(s)  await Until(() => cond, timeoutS)       game frames / game seconds
          Pause()  Resume()  await Step(n)  TimeScale = 0.5  TimeState()
          KeyDown(Key.W)  KeyUp(Key.W)  await Press(Key.Space)  await Hold(Key.W, 2)  await Hold(new[]{Key.W, Key.ShiftLeft}, 1)
          Look(dx, dy)  await Turn(30)  await Turn(0, -10)  await WalkTo(new Vector3(4, 0, -12))  CameraYaw  CameraPitch
          MouseMove(x, y)  await Click(x, y)  await Click(RightButton)  MouseDown()  MouseUp()  Wheel(-1)  TypeText("hi")
          await Act("hold W 2s; turn 30; press Space")                                 the input script (POST /input)
          await Shot("/abs/path.png")  await Shot(path, 800)  await Shot(path, 1280, 720)
        The game's types are in scope (its root namespace is imported), internal and private members included.
        Variables, methods and types you declare stay for the next evals; `using X;` too.
        """;
}

/// <summary>The <c>dbg</c> of evals before the game exposed anything (and what <c>dbg.help()</c> answers then).</summary>
public sealed class DbgRoot
{
    public static readonly DbgRoot Instance = new();
    public string help() => Dbg.Help();
    public string Help() => Dbg.Help();
    public override string ToString() => Dbg.Help();
}

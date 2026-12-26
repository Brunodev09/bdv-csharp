using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using ImGuiNET;

namespace BdvEngine.Dev;

/// <summary>[rewind] The link to the Rewind app — one JSON object per line over 127.0.0.1:<see cref="Port"/> (the next free port
/// if it is taken; the session's link.json says which). App → game: <c>{"cmd":"pause"|"resume"|"toggle"|"status"}</c>,
/// <c>{"cmd":"pins","pins":[{"n":1,"world":[x,y,z],"text":"…"}]}</c>, <c>{"cmd":"pickmode","on":true}</c>, <c>{"cmd":"pickAt","nx":0.5,"ny":0.5}</c> (a click on the paused frame in the app), <c>{"cmd":"shot","path":"…jpg"}</c> (the window with the
/// overlay), <c>{"cmd":"inject","ev":{"k":"KeyDown","key":"W"}}</c> (input, as inputs.jsonl records it; <c>"k":"Look"</c> for mouse look). Game → app:
/// hello, pausing, captured, pauseShot, pick, resumed, status, error. Commands run on the main thread, at the frame's end.</summary>
public static partial class Rewind
{
    private static TcpListener? _listener;
    private static StreamWriter? _out;
    private static readonly object _outLock = new();
    private static readonly ConcurrentQueue<JsonObject> _in = new();

    private static void StartLink()
    {
        for (int p = Port; p < Port + 20; p++)
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, p);
                _listener.Start();
                Port = p;
                break;
            }
            catch (SocketException) { _listener = null; }
        }
        if (_listener == null)
        {
            Console.WriteLine($"[rewind] no free port from {Port}: the app cannot connect (F8 still captures)");
            return;
        }
        File.WriteAllText(Path.Combine(SessionDir, "link.json"), $"{{\"port\":{Port},\"pid\":{Environment.ProcessId}}}");
        var t = new Thread(AcceptLoop) { IsBackground = true, Name = "rewind-link" };
        t.Start();
    }

    private static void AcceptLoop()
    {
        while (true)
        {
            TcpClient c;
            try
            {
                c = _listener!.AcceptTcpClient();
            }
            catch { return; }
            try
            {
                c.NoDelay = true;
                var stream = c.GetStream();
                lock (_outLock)
                {
                    _out?.Dispose();
                    _out = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                }
                _in.Enqueue(new JsonObject { ["cmd"] = "hello" });
                var r = new StreamReader(stream, Encoding.UTF8);
                string? line;
                bool first = true;
                while ((line = r.ReadLine()) != null)
                {
                    var command = Command(line);
                    // a web page can post to this port, with a command in its text: what it sends starts as HTTP does
                    if (first && command == null)
                        break;
                    first = false;
                    if (command != null)
                        _in.Enqueue(command);
                }
            }
            catch { /* the app went away */ }
            lock (_outLock)
            {
                _out?.Dispose();
                _out = null;
            }
            try
            {
                c.Dispose();
            }
            catch { }
        }
    }

    /// <summary>One line of the link, or null when it is no JSON object.</summary>
    private static JsonObject? Command(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Send an event to the app (any thread; dropped when no app is connected).</summary>
    internal static void Send(JsonObject o)
    {
        string s = o.ToJsonString();
        lock (_outLock)
        {
            try
            {
                _out?.WriteLine(s);
            }
            catch { _out = null; }
        }
    }

    private static void PumpLink()
    {
        while (_in.TryDequeue(out var o))
        {
            switch ((string?)o["cmd"])
            {
                case "hello":
                case "status":
                    Send(new JsonObject
                    {
                        ["ev"] = (string?)o["cmd"] == "hello" ? "hello" : "status",
                        ["game"] = G.Name,
                        ["ready"] = G.Ready,
                        ["restore"] = Game != null,
                        ["session"] = Session,
                        ["dir"] = SessionDir,
                        ["paused"] = Paused,
                        ["capture"] = Paused ? CaptureId : null,
                        ["pid"] = Environment.ProcessId,
                        ["secs"] = Secs,
                        ["fps"] = Fps,
                        ["replay"] = _replayDir,
                    });
                    break;
                case "pause":
                    Pause("app");
                    break;
                case "resume":
                    Resume();
                    break;
                case "toggle":
                    if (Paused)
                        Resume();
                    else
                        Pause((string?)o["why"] ?? "app");
                    break;
                case "pickAt":
                    // window points (a click in the game) or 0–1 of the window (a click on the paused frame in the app)
                    if (Paused && o["nx"] is not null)
                        PickAt((float)((double)o["nx"]! * _winW), (float)((double)o["ny"]! * _winH));
                    else if (Paused)
                        PickAt((float)(double)o["x"]!, (float)(double)o["y"]!);
                    break;
                case "pickmode":
                    PickMode = (bool?)o["on"] ?? true;
                    break;
                case "shot":
                    // the window as the player sees it now (the overlay too) → a JPEG; "shot" event when written
                    _shotTo = (string?)o["path"] ?? Path.Combine(SessionDir, $"shot-{DateTime.Now:HHmmss-fff}.jpg");
                    _shotIn = 2;
                    break;
                case "inject":
                    // input as inputs.jsonl records it ({"k":"KeyDown","key":"W"} …), or {"k":"Look","dx":4,"dy":0} (mouse look)
                    if (o["ev"] is JsonObject ev)
                        Inject(ev);
                    break;
                case "pins":
                    _pins.Clear();
                    if (o["pins"] is JsonArray arr)
                        foreach (var n in arr)
                            if (n is JsonObject p && PinOf(p, _pins.Count + 1) is { } pin)
                                _pins.Add(pin);
                    _pending = null;
                    _pendingScreen = null;
                    break;
            }
        }
    }

    // ── the overlay: a banner while paused, the pins, the click being commented ──

    /// <summary>A comment's pin: at its world point, else (a generic pick that hit no world: page UI, empty sky) at its point of the screen (0–1).</summary>
    private readonly record struct Pin(int N, Vector3? World, Vector2? Screen, string Text);
    private static readonly List<Pin> _pins = new();
    private static Vector3? _pending;
    private static Vector2? _pendingScreen;

    /// <summary>A pin from a comment as comments.json / the app's "pins" command has it: <c>{"n", "world":[x,y,z], "screen":[x,y], "text"}</c>.</summary>
    private static Pin? PinOf(JsonObject c, int n)
    {
        Vector3? w = c["world"] is JsonArray a && a.Count == 3 ? new Vector3((float)(double)a[0]!, (float)(double)a[1]!, (float)(double)a[2]!) : null;
        Vector2? s = c["screen"] is JsonArray b && b.Count == 2 ? new Vector2((float)(double)b[0]!, (float)(double)b[1]!) : null;
        if (w == null && s == null)
            return null;
        return new Pin((int?)c["n"] ?? n, w, s, (string?)c["text"] ?? "");
    }

    /// <summary>Engine, in its ImGui pass (window points): the paused banner and the pins.</summary>
    internal static void DrawOverlay(int width, int height)
    {
        if (!Enabled)
            return;
        _winW = Math.Max(1, width);
        _winH = Math.Max(1, height);
        if (!Paused || _wantFull != null && _wantFullEv == "pauseShot")
            return;   // (nothing over the frame pause.jpg is taken from)
        DrawFrozen(width, height);
        var dl = ImGui.GetForegroundDrawList();
        uint ink = ImGui.GetColorU32(new Vector4(1, 1, 1, 1));
        uint dim = ImGui.GetColorU32(new Vector4(0, 0, 0, 0.62f));
        uint red = ImGui.GetColorU32(new Vector4(0.86f, 0.18f, 0.16f, 1));
        uint gold = ImGui.GetColorU32(new Vector4(1f, 0.78f, 0.25f, 1));
        string banner = _replayDir != null
            ? $"REWIND  ·  replay of {Path.GetFileName(_replayDir)}  ·  F8 to play on"
            : $"REWIND  ·  paused  ·  capture {CaptureId}  ·  click the world to comment  ·  F8 to play on";
        var sz = ImGui.CalcTextSize(banner);
        var at = new Vector2((width - sz.X) / 2, 14);
        dl.AddRectFilled(at - new Vector2(14, 7), at + sz + new Vector2(14, 7), dim, 8);
        dl.AddCircleFilled(at + new Vector2(-4, sz.Y / 2), 4, red);
        dl.AddText(at + new Vector2(6, 0), ink, banner);
        Matrix4x4 vp = default;
        bool cam = false;
        try
        {
            cam = G.ViewProj(out vp, out _, out _);
        }
        catch { }
        Vector2? At(Vector3? world, Vector2? screen) =>
            world is { } w && cam ? Project(vp, w) : screen is { } s ? new Vector2(s.X * _winW, s.Y * _winH) : null;
        foreach (var p in _pins)
            if (At(p.World, p.Screen) is { } s)
            {
                dl.AddCircleFilled(s, 13, red);
                dl.AddCircle(s, 13, ink, 0, 2);
                string n = p.N.ToString();
                dl.AddText(s - ImGui.CalcTextSize(n) / 2, ink, n);
                if (p.Text.Length > 0)
                {
                    string t = p.Text.Length > 60 ? p.Text[..60] + "…" : p.Text;
                    var ts = ImGui.CalcTextSize(t);
                    var tp = s + new Vector2(18, -ts.Y / 2);
                    dl.AddRectFilled(tp - new Vector2(6, 3), tp + ts + new Vector2(6, 3), dim, 5);
                    dl.AddText(tp, ink, t);
                }
            }
        if (At(_pending, _pendingScreen) is { } ps)
        {
            dl.AddCircle(ps, 15, gold, 0, 3);
            dl.AddCircleFilled(ps, 4, gold);
        }
    }

    private static Vector2? Project(Matrix4x4 vp, Vector3 w)
    {
        var c = Vector4.Transform(new Vector4(w, 1), vp);
        if (c.W <= 0.001f)
            return null;
        float x = c.X / c.W, y = c.Y / c.W;
        if (x < -1.2f || x > 1.2f || y < -1.2f || y > 1.2f)
            return null;
        return new Vector2((x + 1) / 2 * _winW, (1 - y) / 2 * _winH);
    }
}

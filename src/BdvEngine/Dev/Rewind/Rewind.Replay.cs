using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;

namespace BdvEngine.Dev;

/// <summary>[rewind] Reproducing a capture (what Claude runs: <c>BDV_REWIND_REPLAY="capture-dir;mode=state|replay"</c>, with
/// BDV_REWIND set as usual).
/// <list type="bullet">
/// <item><b>state</b> (default): the game state AT the pause (pause_state.json) loaded in place, frozen, the capture's pins shown —
/// the exact moment each comment was left.</item>
/// <item><b>replay</b>: the snapshot from ≥ 30 s before loaded, the recorded input fed back on its own timing (mouse look as
/// deltas), then paused at the same moment with a NEW capture (its frames to compare with the original's) and the pins shown.
/// The game is not deterministic: the replay follows the same input, not necessarily the same events.</item>
/// </list></summary>
public static partial class Rewind
{
    private static readonly string? _replayDir;
    private static readonly string _replayMode = "state";   // (both set by the static constructor in Rewind.cs)
    private static bool _replaying, _replayInjecting, _replayStarted;
    private static int _replaySettle = -1;
    private readonly record struct RIn(double T, string K, JsonObject O);
    private static List<RIn>? _replayInputs;
    private static int _replayNext;
    private static double _replayT0;
    private static float _lastX = float.NaN, _lastY = float.NaN;

    /// <summary>The capture being replayed (null when none).</summary>
    public static string? ReplayDir => _replayDir;

    private static void ReplayTick()
    {
        if (_replayDir == null || !_replayStarted && !G.Ready)
            return;
        if (!_replayStarted)
        {
            _replayStarted = true;
            if (Game == null)
            {
                Console.WriteLine($"[rewind] replay: {G.Name} has no Rewind state hook (IRewindGame), so it cannot open a capture; it runs from its start");
                Send(new JsonObject { ["ev"] = "error", ["message"] = $"{G.Name} has no Rewind state hook: it cannot open a capture (it runs from its start)" });
                return;
            }
            string file = _replayMode == "replay" ? "snapshot.json" : "pause_state.json";
            string path = Path.Combine(_replayDir, file);
            if (!File.Exists(path))
            {
                Console.WriteLine($"[rewind] replay: {file} is missing in {_replayDir}");
                return;
            }
            Console.WriteLine($"[rewind] replay ({_replayMode}): loading {file}");
            _replaying = true;
            Game!.Restore(File.ReadAllText(path), () => _replaySettle = 45);   // (a few frames for the world to settle)
            return;
        }
        if (_replaySettle > 0 && --_replaySettle == 0)
        {
            if (_replayMode == "replay")
            {
                _replayInputs = LoadInputs(Path.Combine(_replayDir, "inputs.jsonl"));
                // times in inputs.jsonl are seconds relative to the pause (negative); the snapshot was taken at snapT: the feed
                // starts there now, and the pause moment (t = 0) comes -snapT seconds later
                var cap = JsonNode.Parse(File.ReadAllText(Path.Combine(_replayDir, "capture.json")));
                double snapT = (double?)cap?["snapshot"]?["t"] ?? (_replayInputs.Count > 0 ? _replayInputs[0].T : -Secs);
                _replayT0 = Now - snapT;
                _replayNext = 0;
                Console.WriteLine($"[rewind] replay: feeding {_replayInputs.Count} inputs over {-snapT:0.0} s");
            }
            else
                FreezeWithPins();
            return;
        }
        if (_replayInputs != null)
        {
            double t = Now - _replayT0;   // relative to the pause, as recorded
            _replayInjecting = true;
            try
            {
                while (_replayNext < _replayInputs.Count && _replayInputs[_replayNext].T <= t)
                    Inject(_replayInputs[_replayNext++].O);
            }
            finally { _replayInjecting = false; }
            if (t >= 0 && _replayNext >= _replayInputs.Count)
            {
                _replayInputs = null;
                _replaying = false;
                Pause($"replay of {Path.GetFileName(_replayDir)}");
                LoadPins();
            }
        }
    }

    private static void FreezeWithPins()
    {
        _replaying = false;
        Paused = true;
        try { Game?.Freeze(true); } catch { }
        CaptureId = Path.GetFileName(_replayDir);
        LoadPins();
        Console.WriteLine($"[rewind] replay: frozen at the moment of {CaptureId} with {_pins.Count} pin(s)");
        Send(new JsonObject { ["ev"] = "replayReady", ["capture"] = CaptureId, ["pins"] = _pins.Count });
    }

    private static void LoadPins()
    {
        var f = Path.Combine(_replayDir!, "comments.json");
        if (!File.Exists(f))
            return;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(f)) is JsonObject o && o["comments"] is JsonArray arr)
            {
                _pins.Clear();
                foreach (var n in arr)
                    if (n is JsonObject c && PinOf(c, _pins.Count + 1) is { } pin)
                        _pins.Add(pin);
            }
        }
        catch (Exception ex) { Console.WriteLine($"[rewind] replay: comments.json unreadable: {ex.Message}"); }
    }

    private static List<RIn> LoadInputs(string path)
    {
        var list = new List<RIn>();
        if (!File.Exists(path))
            return list;
        foreach (var line in File.ReadLines(path))
            if (JsonNode.Parse(line) is JsonObject o)
                list.Add(new RIn((double?)o["t"] ?? 0, (string?)o["k"] ?? "", o));
        return list;
    }

    private static void Inject(JsonObject o)
    {
        var k = (string?)o["k"];
        float x = (float?)(double?)o["x"] ?? 0, y = (float?)(double?)o["y"] ?? 0;
        switch (k)
        {
            case "KeyDown" or "KeyUp":
                if (Enum.TryParse<Key>((string?)o["key"], out var key))
                    InputManager.InjectRaw(new RawInputEvent { Kind = k == "KeyDown" ? RawInputKind.KeyDown : RawInputKind.KeyUp, Key = key });
                break;
            case "Char":
                InputManager.InjectRaw(new RawInputEvent { Kind = RawInputKind.Char, Char = (int?)o["ch"] ?? 0 });
                break;
            case "MouseDown" or "MouseUp":
                if (Enum.TryParse<MouseButton>((string?)o["btn"], out var b))
                    InputManager.InjectRaw(new RawInputEvent { Kind = k == "MouseDown" ? RawInputKind.MouseDown : RawInputKind.MouseUp, Button = b, X = x, Y = y });
                break;
            case "MouseMove":
                // mouse look is the movement between positions (locked pointer): fed as deltas
                if (!float.IsNaN(_lastX))
                    InputManager.InjectLook(x - _lastX, y - _lastY);
                _lastX = x;
                _lastY = y;
                break;
            case "Look":
                InputManager.InjectLook((float?)(double?)o["dx"] ?? 0, (float?)(double?)o["dy"] ?? 0);
                break;
            case "Wheel":
                InputManager.InjectRaw(new RawInputEvent { Kind = RawInputKind.Wheel, Dx = (float?)(double?)o["dx"] ?? 0, Dy = (float?)(double?)o["dy"] ?? 0 });
                break;
        }
    }

    internal static string ParseReplay(string spec, out string mode)
    {
        mode = "state";
        var parts = spec.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var p in parts.Skip(1))
        {
            var kv = p.Split('=', 2);
            if (kv.Length == 2 && kv[0].Trim() == "mode")
                mode = kv[1].Trim() == "replay" ? "replay" : "state";
        }
        return parts[0].Trim();
    }
}

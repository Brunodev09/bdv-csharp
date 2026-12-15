using System.Numerics;
using System.Text.Json.Nodes;
using Silk.NET.Input;

namespace BdvEngine;

/// <summary>Gamepad buttons (Xbox layout names; South = A, East = B, West = X, North = Y).</summary>
public enum PadButton
{
    A, B, X, Y, LeftBumper, RightBumper, Back, Start, Home, LeftStick, RightStick, DPadUp, DPadRight, DPadDown, DPadLeft,
}

/// <summary>The modifier keys held when a key or mouse event happened (DOM <c>ctrlKey</c> / <c>shiftKey</c> / <c>altKey</c> /
/// <c>metaKey</c>). <see cref="CommandOrCtrl"/> is Cmd on macOS and Ctrl elsewhere (shortcut code).</summary>
public abstract class InputEventWithModifiers : InputEvent
{
    public bool Shift
    {
        get; init;
    }
    public bool Ctrl
    {
        get; init;
    }
    public bool Alt
    {
        get; init;
    }
    /// <summary>Cmd on macOS, the Windows key elsewhere.</summary>
    public bool Meta
    {
        get; init;
    }
    /// <summary>The platform's shortcut modifier: Cmd on macOS, Ctrl elsewhere (either counts on macOS).</summary>
    public bool CommandOrCtrl => OperatingSystem.IsMacOS() ? Meta || Ctrl : Ctrl;

    internal static (bool shift, bool ctrl, bool alt, bool meta) Held() => (
        InputManager.IsKeyDown(Key.ShiftLeft) || InputManager.IsKeyDown(Key.ShiftRight),
        InputManager.IsKeyDown(Key.ControlLeft) || InputManager.IsKeyDown(Key.ControlRight),
        InputManager.IsKeyDown(Key.AltLeft) || InputManager.IsKeyDown(Key.AltRight),
        InputManager.IsKeyDown(Key.SuperLeft) || InputManager.IsKeyDown(Key.SuperRight));
}

public sealed class InputEventKey : InputEventWithModifiers
{
    public Key Key
    {
        get; init;
    }
    public bool Pressed
    {
        get; init;
    }
    public bool Echo
    {
        get; init;
    }
    public override bool IsPressed => Pressed;
    public override bool IsEcho => Echo;
    public override string ToString() => $"Key {Key} {(Pressed ? "down" : "up")}{(Echo ? " (echo)" : "")}";
}

/// <summary>Text typed on the keyboard (one character, or a composed string), in order with the key events —
/// DOM <c>keydown.key</c> for printable keys, Godot's <c>InputEventKey.unicode</c>. Shortcuts (Cmd/Ctrl + letter)
/// produce no text.</summary>
public sealed class InputEventText : InputEvent
{
    public required string Text
    {
        get; init;
    }
    public override bool IsPressed => true;
    public override string ToString() => $"Text \"{Text}\"";
}

public sealed class InputEventMouseButton : InputEventWithModifiers
{
    public MouseButton Button
    {
        get; init;
    }
    /// <summary>DOM <c>MouseEvent.button</c>: 0 left, 1 middle, 2 right, 3+ the others.</summary>
    public int ButtonIndex => Button switch { MouseButton.Left => 0, MouseButton.Middle => 1, MouseButton.Right => 2, _ => 3 + Math.Max(0, (int)Button - (int)MouseButton.Button4) };
    public bool IsLeft => Button == MouseButton.Left;
    public bool IsRight => Button == MouseButton.Right;
    public bool IsMiddle => Button == MouseButton.Middle;
    public bool Pressed
    {
        get; init;
    }
    public Vector2 Position
    {
        get; init;
    }
    public override bool IsPressed => Pressed;
    public override string ToString() => $"Mouse {Button} {(Pressed ? "down" : "up")} at {Position}";
}

public sealed class InputEventMouseMotion : InputEvent
{
    public Vector2 Position
    {
        get; init;
    }
    public Vector2 Relative
    {
        get; init;
    }
    public override bool IsMotion => true;
    public override string ToString() => $"Mouse move {Relative} to {Position}";
}

public sealed class InputEventScroll : InputEvent
{
    public Vector2 Delta
    {
        get; init;
    }
    public Vector2 Position
    {
        get; init;
    }
    public override bool IsPressed => true;
    public override string ToString() => $"Scroll {Delta}";
}

public sealed class InputEventPadButton : InputEvent
{
    public int Device
    {
        get; init;
    }
    public PadButton Button
    {
        get; init;
    }
    public bool Pressed
    {
        get; init;
    }
    public override bool IsPressed => Pressed;
    public override string ToString() => $"Pad{Device} {Button} {(Pressed ? "down" : "up")}";
}

/// <summary>An action pressed/released by code (<see cref="Input.ActionPress"/>) — scripted play, tests, touch UIs.</summary>
public sealed class InputEventAction : InputEvent
{
    public required string Action
    {
        get; init;
    }
    public bool Pressed
    {
        get; init;
    }
    public float Strength { get; init; } = 1f;
    public override bool IsPressed => Pressed;
    public override string ToString() => $"Action {Action} {(Pressed ? "pressed" : "released")}";
}

/// <summary>
/// Named input actions — Godot's <c>Input</c> + <c>InputMap</c>. Bind actions once in <c>project.json</c>
/// (<c>"input": { "move_left": ["A", "Left", "Pad:LeftX-"], "attack": ["Space", "Mouse:Left", "Pad:A"] }</c>), then
/// ask by name anywhere: <c>Input.IsActionPressed("attack")</c>, <c>Input.GetVector("move_left", "move_right",
/// "move_up", "move_down")</c>.
///
/// <para><b>Binding strings</b>: a key name from <see cref="Key"/> (<c>"A"</c>, <c>"Space"</c>, <c>"Left"</c>,
/// <c>"Escape"</c>, <c>"ShiftLeft"</c>, <c>"Number1"</c>); <c>"Mouse:Left|Right|Middle|WheelUp|WheelDown"</c>;
/// <c>"Pad:A|B|X|Y|LeftBumper|RightBumper|Back|Start|DPadUp|…"</c>; pad axes <c>"Pad:LeftX-"</c>, <c>"Pad:LeftX+"</c>,
/// <c>"Pad:LeftY-"</c> (up), <c>"Pad:LeftY+"</c>, <c>"Pad:RightX±"</c>, <c>"Pad:RightY±"</c>, <c>"Pad:LeftTrigger"</c>,
/// <c>"Pad:RightTrigger"</c>. An action entry can also be <c>{ "deadzone": 0.3, "bindings": [...] }</c>.</para>
///
/// <para>Keyboard bindings read as released while a UI text field has the keyboard
/// (<see cref="InputManager.UiWantsKeyboard"/>), so typing never moves the player.</para>
/// </summary>
public static class Input
{
    private sealed class Action
    {
        public required string Name;
        public float Deadzone = 0.25f;
        public readonly List<Binding> Bindings = new();
        public float Strength, PrevStrength;
        public bool JustPressed, JustReleased;
        public float Simulated = -1f;     // ActionPress/Release; -1 = not simulated
        public bool SimEdgeDown, SimEdgeUp;
    }

    private enum BindKind
    {
        Key, Mouse, Wheel, PadButton, PadAxis, PadTrigger
    }

    private readonly record struct Binding(BindKind Kind, int Code, int Sign, string Text);

    private static readonly Dictionary<string, Action> _actions = new(StringComparer.Ordinal);
    private static readonly List<InputEvent> _queue = new();
    private static double _lastRefresh = double.NaN;
    private static IInputContext? _attached;
    private static float _wheelThisFrame;

    // ── the map ────────────────────────────────────────────────────────────────────────────────

    /// <summary>Define (or replace) an action with bindings (strings as in <c>project.json</c>).</summary>
    public static void AddAction(string action, params string[] bindings) => AddAction(action, 0.25f, bindings);

    public static void AddAction(string action, float deadzone, params string[] bindings)
    {
        var a = new Action { Name = action, Deadzone = deadzone };
        foreach (var b in bindings)
            if (ParseBinding(b) is { } pb)
                a.Bindings.Add(pb);
            else
                Console.Error.WriteLine($"[input] action '{action}': can't parse binding '{b}' (see Input docs: \"A\", \"Mouse:Left\", \"Pad:A\", \"Pad:LeftX-\")");
        _actions[action] = a;
    }

    /// <summary>Add one more binding to an existing action (creates the action when missing).</summary>
    public static void AddBinding(string action, string binding)
    {
        if (!_actions.TryGetValue(action, out var a))
        {
            AddAction(action, binding);
            return;
        }
        if (ParseBinding(binding) is { } pb)
            a.Bindings.Add(pb);
    }

    public static bool HasAction(string action) => _actions.ContainsKey(action);
    public static void RemoveAction(string action) => _actions.Remove(action);
    public static void ClearActions() => _actions.Clear();
    public static IReadOnlyCollection<string> Actions => _actions.Keys;
    /// <summary>The binding strings of an action (normalised) — the editor's input-map view.</summary>
    public static IReadOnlyList<string> BindingsOf(string action)
        => _actions.TryGetValue(action, out var a) ? a.Bindings.Select(b => b.Text).ToList() : Array.Empty<string>();

    /// <summary>Load the <c>"input"</c> object of <c>project.json</c>.</summary>
    public static void LoadMap(JsonObject? map)
    {
        if (map == null)
            return;
        foreach (var (name, val) in map)
        {
            float dz = 0.25f;
            JsonArray? arr = val as JsonArray;
            if (val is JsonObject o)
            {
                if (o["deadzone"] is { } d)
                    dz = (float)JsonNum.D(d);
                arr = o["bindings"] as JsonArray;
            }
            else if (val is JsonValue single && single.TryGetValue<string>(out var one))
                arr = new JsonArray(one);
            AddAction(name, dz, arr?.Select(x => JsonNum.Str(x) ?? "").Where(x => x != "").ToArray() ?? Array.Empty<string>());
        }
    }

    // ── queries ────────────────────────────────────────────────────────────────────────────────

    /// <summary>Held down right now.</summary>
    public static bool IsActionPressed(string action) => Get(action) is { } a && a.Strength > a.Deadzone;
    /// <summary>Went down this frame.</summary>
    public static bool IsActionJustPressed(string action) => Get(action)?.JustPressed ?? false;
    /// <summary>Came up this frame.</summary>
    public static bool IsActionJustReleased(string action) => Get(action)?.JustReleased ?? false;
    /// <summary>0..1 (analog for sticks/triggers, 0 or 1 for keys).</summary>
    public static float GetActionStrength(string action) => Get(action) is { } a && a.Strength > a.Deadzone ? a.Strength : 0f;
    /// <summary><c>Strength(positive) - Strength(negative)</c>, -1..1.</summary>
    public static float GetAxis(string negative, string positive) => GetActionStrength(positive) - GetActionStrength(negative);

    /// <summary>A 2D direction from four actions, length clamped to 1 (diagonals aren't faster) — Godot
    /// <c>Input.get_vector</c>. Y grows with <paramref name="positiveY"/> ("down" on screen, "back" in 3D).</summary>
    public static Vector2 GetVector(string negativeX, string positiveX, string negativeY, string positiveY)
    {
        var v = new Vector2(GetAxis(negativeX, positiveX), GetAxis(negativeY, positiveY));
        float l = v.Length();
        return l > 1f ? v / l : v;
    }

    /// <summary>Raw key state (no action) — prefer actions in game code.</summary>
    public static bool IsKeyPressed(Key key) => InputManager.IsKeyDown(key);
    public static Vector2 MousePosition => InputManager.GetMousePosition();

    /// <summary>Press an action from code until <see cref="ActionRelease"/> (Godot <c>action_press</c>) — scripted
    /// play and tests drive the game exactly as a player would. Also queues an <see cref="InputEventAction"/>.</summary>
    public static void ActionPress(string action, float strength = 1f)
    {
        var a = GetOrCreate(action);
        if (a.Simulated <= 0)
            a.SimEdgeDown = true;
        a.Simulated = strength;
        _queue.Add(new InputEventAction { Action = action, Pressed = true, Strength = strength });
    }

    public static void ActionRelease(string action)
    {
        if (!_actions.TryGetValue(action, out var a))
            return;
        if (a.Simulated > 0)
            a.SimEdgeUp = true;
        a.Simulated = -1f;
        _queue.Add(new InputEventAction { Action = action, Pressed = false, Strength = 0 });
    }

    /// <summary>Release every simulated action.</summary>
    public static void ReleaseAllSimulated()
    {
        foreach (var a in _actions.Values)
        if (a.Simulated > 0)
            ActionRelease(a.Name);
    }

    /// <summary>Feed an event into the tree's input dispatch, as if it came from a device (Godot <c>parse_input_event</c>).</summary>
    public static void ParseInputEvent(InputEvent e) => _queue.Add(e);

    // ── per-frame state ────────────────────────────────────────────────────────────────────────

    private static Action? Get(string action)
    {
        Refresh();
        if (_actions.TryGetValue(action, out var a))
            return a;
        WarnUnknown(action);
        return null;
    }

    private static Action GetOrCreate(string action)
    {
        if (!_actions.TryGetValue(action, out var a))
            _actions[action] = a = new Action { Name = action };
        return a;
    }

    private static readonly HashSet<string> _warned = new();
    private static void WarnUnknown(string action)
    {
        if (_warned.Add(action))
            Console.Error.WriteLine($"[input] unknown action '{action}' — define it in project.json \"input\" (known: {string.Join(", ", _actions.Keys)})");
    }

    /// <summary>Recompute action states for this frame (idempotent within a frame; the tree calls it first thing).</summary>
    public static void Refresh()
    {
        if (_lastRefresh == Time.Total)
            return;
        _lastRefresh = Time.Total;
        AttachDevices();
        bool kbBlocked = InputManager.UiWantsKeyboard;
        foreach (var a in _actions.Values)
        {
            a.PrevStrength = a.Strength;
            float s = 0f;
            bool edgeDown = false;
            foreach (var b in a.Bindings)
            {
                var (v, pressedNow) = Sample(b, kbBlocked);
                if (v > s)
                    s = v;
                edgeDown |= pressedNow;
            }
            if (a.Simulated > 0)
                s = MathF.Max(s, a.Simulated);
            a.Strength = s;
            bool down = s > a.Deadzone, wasDown = a.PrevStrength > a.Deadzone;
            a.JustPressed = (down && !wasDown) || edgeDown || a.SimEdgeDown;
            a.JustReleased = (!down && wasDown) || (a.SimEdgeUp && !down);
            a.SimEdgeDown = a.SimEdgeUp = false;
        }
        _wheelThisFrame = 0;
    }

    private static (float Value, bool PressedThisFrame) Sample(Binding b, bool kbBlocked)
    {
        switch (b.Kind)
        {
            case BindKind.Key:
                if (kbBlocked)
                    return (0, false);
                var k = (Key)b.Code;
                return (InputManager.IsKeyDown(k) ? 1f : 0f, InputManager.WasKeyPressed(k));
            case BindKind.Mouse:
                {
                    if (InputManager.UiWantsMouse)
                        return (0, false);
                    var mb = (MouseButton)b.Code;
                    bool down = mb switch
                    {
                        MouseButton.Left => InputManager.IsLeftDown,
                        MouseButton.Right => InputManager.IsRightDown,
                        MouseButton.Middle => InputManager.IsMiddleDown,
                        _ => false
                    };
                    return (down ? 1f : 0f, InputManager.WasMousePressed(mb));
                }
            case BindKind.Wheel:
                return (b.Sign > 0 ? MathF.Max(0, _wheelThisFrame) : MathF.Max(0, -_wheelThisFrame), false);
            case BindKind.PadButton:
                foreach (var pad in Pads())
                    foreach (var btn in pad.Buttons)
                        if ((int)btn.Name == b.Code && btn.Pressed)
                            return (1f, false);
                return (0, false);
            case BindKind.PadAxis:
                {
                    float best = 0;
                    foreach (var pad in Pads())
                    {
                        int stick = b.Code / 2, axis = b.Code % 2;
                        if (stick >= pad.Thumbsticks.Count)
                            continue;
                        var t = pad.Thumbsticks[stick];
                        float v = (axis == 0 ? t.X : t.Y) * b.Sign;
                        if (v > best)
                            best = v;
                    }
                    return (best, false);
                }
            case BindKind.PadTrigger:
                {
                    float best = 0;
                    foreach (var pad in Pads())
                        if (b.Code < pad.Triggers.Count)
                            best = MathF.Max(best, pad.Triggers[b.Code].Position);
                    return (best, false);
                }
        }
        return (0, false);
    }

    private static IEnumerable<IGamepad> Pads() => InputManager.Context?.Gamepads.Where(g => g.IsConnected) ?? Enumerable.Empty<IGamepad>();

    // ── event capture ──────────────────────────────────────────────────────────────────────────

    private static void AttachDevices()
    {
        var ctx = InputManager.Context;
        if (ctx == null || ReferenceEquals(ctx, _attached))
            return;
        _attached = ctx;
        foreach (var kb in ctx.Keyboards)
        {
            kb.KeyDown += (_, key, _) =>
            {
                var (sh, ct, al, me) = InputEventWithModifiers.Held();
                _queue.Add(new InputEventKey { Key = (Key)key, Pressed = true, Echo = InputManager.IsKeyDown((Key)key) && !InputManager.WasKeyPressed((Key)key), Shift = sh, Ctrl = ct, Alt = al, Meta = me });
            };
            kb.KeyUp += (_, key, _) =>
            {
                var (sh, ct, al, me) = InputEventWithModifiers.Held();
                _queue.Add(new InputEventKey { Key = (Key)key, Pressed = false, Shift = sh, Ctrl = ct, Alt = al, Meta = me });
            };
            kb.KeyChar += (_, c) =>
            {
                if (char.IsControl(c))
                    return;
                // a surrogate pair arrives as two chars: join them into one event
                if (char.IsLowSurrogate(c) && _queue.Count > 0 && _queue[^1] is InputEventText t && t.Text.Length == 1 && char.IsHighSurrogate(t.Text[0]))
                    _queue[^1] = new InputEventText { Text = t.Text + c };
                else
                    _queue.Add(new InputEventText { Text = c.ToString() });
            };
        }
        foreach (var m in ctx.Mice)
        {
            Vector2 last = default;
            bool have = false;
            m.MouseDown += (_, silkButton) =>
            {
                var (sh, ct, al, me) = InputEventWithModifiers.Held();
                _queue.Add(new InputEventMouseButton { Button = (MouseButton)silkButton, Pressed = true, Position = InputManager.GetMousePosition(), Shift = sh, Ctrl = ct, Alt = al, Meta = me });
            };
            m.MouseUp += (_, silkButton) =>
            {
                var (sh, ct, al, me) = InputEventWithModifiers.Held();
                _queue.Add(new InputEventMouseButton { Button = (MouseButton)silkButton, Pressed = false, Position = InputManager.GetMousePosition(), Shift = sh, Ctrl = ct, Alt = al, Meta = me });
            };
            m.MouseMove += (_, p) =>
            {
                var pos = new Vector2(p.X, p.Y);
                var rel = have ? pos - last : Vector2.Zero;
                last = pos;
                have = true;
                // coalesce consecutive motion events (one per frame is plenty)
                if (_queue.Count > 0 && _queue[^1] is InputEventMouseMotion prev)
                    _queue[^1] = new InputEventMouseMotion { Position = pos, Relative = prev.Relative + rel };
                else
                    _queue.Add(new InputEventMouseMotion { Position = pos, Relative = rel });
            };
            m.Scroll += (_, w) =>
            {
                _wheelThisFrame += w.Y;
                _queue.Add(new InputEventScroll { Delta = new Vector2(w.X, w.Y), Position = InputManager.GetMousePosition() });
            };
        }
        foreach (var pad in ctx.Gamepads)
        {
            int dev = pad.Index;
            pad.ButtonDown += (_, b) => _queue.Add(new InputEventPadButton { Device = dev, Button = (PadButton)Math.Max(0, (int)b.Name), Pressed = true });
            pad.ButtonUp += (_, b) => _queue.Add(new InputEventPadButton { Device = dev, Button = (PadButton)Math.Max(0, (int)b.Name), Pressed = false });
        }
    }

    internal static List<InputEvent> DrainEvents()
    {
        if (_queue.Count == 0)
            return _empty;
        var batch = new List<InputEvent>(_queue);
        _queue.Clear();
        return batch;
    }
    private static readonly List<InputEvent> _empty = new();

    internal static bool EventMatches(InputEvent e, string action)
    {
        if (!_actions.TryGetValue(action, out var a))
            return false;
        if (e is InputEventAction ea)
            return ea.Action == action;
        foreach (var b in a.Bindings)
        {
            switch (e)
            {
                case InputEventKey k when b.Kind == BindKind.Key && (Key)b.Code == k.Key:
                    return true;
                case InputEventMouseButton mb when b.Kind == BindKind.Mouse && (MouseButton)b.Code == mb.Button:
                    return true;
                case InputEventScroll sc when b.Kind == BindKind.Wheel && Math.Sign(sc.Delta.Y) == b.Sign:
                    return true;
                case InputEventPadButton pb when b.Kind == BindKind.PadButton && b.Code == (int)pb.Button:
                    return true;
            }
        }
        return false;
    }

    // ── binding parser ─────────────────────────────────────────────────────────────────────────

    private static Binding? ParseBinding(string text)
    {
        var t = text.Trim();
        int colon = t.IndexOf(':');
        string dev = colon < 0 ? "key" : t[..colon].ToLowerInvariant();
        string name = colon < 0 ? t : t[(colon + 1)..];
        switch (dev)
        {
            case "key":
                if (Enum.TryParse<Key>(name, true, out var k) && k != Key.Unknown)
                    return new Binding(BindKind.Key, (int)k, 1, k.ToString());
                // friendly aliases
                var alias = name.ToLowerInvariant() switch
                {
                    "shift" => Key.ShiftLeft,
                    "ctrl" or "control" => Key.ControlLeft,
                    "alt" => Key.AltLeft,
                    "esc" => Key.Escape,
                    "return" => Key.Enter,
                    "0" => Key.Number0,
                    "1" => Key.Number1,
                    "2" => Key.Number2,
                    "3" => Key.Number3,
                    "4" => Key.Number4,
                    "5" => Key.Number5,
                    "6" => Key.Number6,
                    "7" => Key.Number7,
                    "8" => Key.Number8,
                    "9" => Key.Number9,
                    _ => Key.Unknown,
                };
                return alias == Key.Unknown ? null : new Binding(BindKind.Key, (int)alias, 1, alias.ToString());
            case "mouse":
                switch (name.ToLowerInvariant())
                {
                    case "wheelup":
                        return new Binding(BindKind.Wheel, 0, 1, "Mouse:WheelUp");
                    case "wheeldown":
                        return new Binding(BindKind.Wheel, 0, -1, "Mouse:WheelDown");
                }
                return Enum.TryParse<MouseButton>(name, true, out var mb) ? new Binding(BindKind.Mouse, (int)mb, 1, $"Mouse:{mb}") : null;
            case "pad":
            case "joy":
                {
                    var n = name.Replace(" ", "");
                    if (n.Equals("LeftTrigger", StringComparison.OrdinalIgnoreCase))
                        return new Binding(BindKind.PadTrigger, 0, 1, "Pad:LeftTrigger");
                    if (n.Equals("RightTrigger", StringComparison.OrdinalIgnoreCase))
                        return new Binding(BindKind.PadTrigger, 1, 1, "Pad:RightTrigger");
                    if (n.Length >= 3 && (n.EndsWith('+') || n.EndsWith('-')))
                    {
                        int sign = n.EndsWith('+') ? 1 : -1;
                        var axisName = n[..^1].ToLowerInvariant();
                        int code = axisName switch
                        {
                            "leftx" => 0,
                            "lefty" => 1,
                            "rightx" => 2,
                            "righty" => 3,
                            _ => -1
                        };
                        if (code >= 0)
                            return new Binding(BindKind.PadAxis, code, sign, $"Pad:{n[..^1]}{n[^1]}");
                    }
                    var btn = n.ToLowerInvariant() switch
                    {
                        "south" => "A",
                        "east" => "B",
                        "west" => "X",
                        "north" => "Y",
                        _ => n
                    };
                    return Enum.TryParse<PadButton>(btn, true, out var pb) ? new Binding(BindKind.PadButton, (int)ToSilk(pb), 1, $"Pad:{pb}") : null;
                }
        }
        return null;
    }

    // Silk's ButtonName starts with Unknown = -1, A = 0 … DPadLeft; ours mirrors from A.
    private static ButtonName ToSilk(PadButton b) => Enum.Parse<ButtonName>(b.ToString());
}

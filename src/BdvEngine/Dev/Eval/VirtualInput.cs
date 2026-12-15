using System.Globalization;
using System.Numerics;
using Silk.NET.Input;

namespace BdvEngine.Dev;

/// <summary>
/// Synthetic keyboard and mouse for evals, tests and tools: every call goes through <see cref="InputManager"/>'s injection
/// path, so the game sees exactly what a real device would produce — <see cref="InputManager.IsKeyDown"/>,
/// <see cref="InputManager.WasKeyPressed"/>, <see cref="InputManager.MouseDelta"/> (mouse look), buttons, wheel, typed text,
/// and the ordered raw events the DOM and the input map read. Under the docked editor the injected input reaches the game
/// even when the Viewport panel does not have focus. The awaiting helpers (hold a key for 2 s, turn 30°, walk to a point)
/// are in <see cref="EvalApi"/>; the text form for HTTP and the CLI is <see cref="InputScript"/>.
/// </summary>
public static class VirtualInput
{
    private static readonly HashSet<Key> s_keys = new();
    private static readonly HashSet<MouseButton> s_buttons = new();
    private static readonly Dictionary<Key, EvalJob?> s_keyOwner = new();

    /// <summary>Keys currently held down by injection.</summary>
    public static IReadOnlyCollection<Key> HeldKeys => s_keys;

    public static void KeyDown(Key key)
    {
        s_keys.Add(key);
        s_keyOwner[key] = EvalService.Current;
        ToImGui(key, true);
        // a key typed into the F12 console's prompt is the prompt's (as with a real keyboard); F12 itself toggles the console
        if (!DevConsole.PromptFocused || key == Key.F12)
            InputManager.InjectRaw(new RawInputEvent { Kind = RawInputKind.KeyDown, Key = key });
        Touch();
    }

    public static void KeyUp(Key key)
    {
        s_keys.Remove(key);
        s_keyOwner.Remove(key);
        ToImGui(key, false);
        InputManager.InjectRaw(new RawInputEvent { Kind = RawInputKind.KeyUp, Key = key });
        Touch();
    }

    /// <summary>Typed characters (text fields, <see cref="InputManager.ConsumeTypedString"/>, ImGui fields such as the F12
    /// console's prompt).</summary>
    public static void Text(string text)
    {
        bool prompt = DevConsole.PromptFocused;
        foreach (var c in text ?? "")
        {
            if (HasImGui)
                ImGuiNET.ImGui.GetIO().AddInputCharacter(c);
            if (!prompt)
                InputManager.InjectRaw(new RawInputEvent { Kind = RawInputKind.Char, Char = c });
        }
        Touch();
    }

    // ImGui reads the real keyboard through its own device hooks: injected keys are handed to it too, so ImGui UIs (the F12
    // console, the editor's fields) take injected typing like a real keyboard's.
    private static bool HasImGui => ImGuiNET.ImGui.GetCurrentContext() != IntPtr.Zero;

    private static void ToImGui(Key k, bool down)
    {
        if (!HasImGui || !Engine.ImGuiTakesInput)
            return;   // [malleus-procleak] only while ImGui's frames run (they drain it)
        var ik = k switch
        {
            Key.Enter => ImGuiNET.ImGuiKey.Enter,
            Key.KeypadEnter => ImGuiNET.ImGuiKey.KeypadEnter,
            Key.Escape => ImGuiNET.ImGuiKey.Escape,
            Key.Tab => ImGuiNET.ImGuiKey.Tab,
            Key.Backspace => ImGuiNET.ImGuiKey.Backspace,
            Key.Delete => ImGuiNET.ImGuiKey.Delete,
            Key.Left => ImGuiNET.ImGuiKey.LeftArrow,
            Key.Right => ImGuiNET.ImGuiKey.RightArrow,
            Key.Up => ImGuiNET.ImGuiKey.UpArrow,
            Key.Down => ImGuiNET.ImGuiKey.DownArrow,
            Key.Home => ImGuiNET.ImGuiKey.Home,
            Key.End => ImGuiNET.ImGuiKey.End,
            Key.PageUp => ImGuiNET.ImGuiKey.PageUp,
            Key.PageDown => ImGuiNET.ImGuiKey.PageDown,
            Key.Space => ImGuiNET.ImGuiKey.Space,
            Key.ShiftLeft => ImGuiNET.ImGuiKey.LeftShift,
            Key.ShiftRight => ImGuiNET.ImGuiKey.RightShift,
            Key.ControlLeft => ImGuiNET.ImGuiKey.LeftCtrl,
            Key.ControlRight => ImGuiNET.ImGuiKey.RightCtrl,
            Key.AltLeft => ImGuiNET.ImGuiKey.LeftAlt,
            Key.AltRight => ImGuiNET.ImGuiKey.RightAlt,
            Key.SuperLeft => ImGuiNET.ImGuiKey.LeftSuper,
            Key.SuperRight => ImGuiNET.ImGuiKey.RightSuper,
            >= Key.A and <= Key.Z => ImGuiNET.ImGuiKey.A + (k - Key.A),
            >= Key.Number0 and <= Key.Number9 => ImGuiNET.ImGuiKey._0 + (k - Key.Number0),
            >= Key.F1 and <= Key.F12 => ImGuiNET.ImGuiKey.F1 + (k - Key.F1),
            _ => ImGuiNET.ImGuiKey.None,
        };
        if (ik != ImGuiNET.ImGuiKey.None)
            ImGuiNET.ImGui.GetIO().AddKeyEvent(ik, down);
    }

    /// <summary>Move the pointer to (<paramref name="x"/>, <paramref name="y"/>) in the game's viewport pixels (logical; under the
    /// editor, relative to the Viewport panel, as the game reads <see cref="InputManager.GetMousePosition"/>).</summary>
    public static void MouseMove(float x, float y)
    {
        var p = ToWindow(x, y);
        InputManager.InjectRaw(new RawInputEvent { Kind = RawInputKind.MouseMove, X = p.X, Y = p.Y });
        Touch();
    }

    /// <summary>Relative mouse motion in pixels (x right, y down): what mouse look reads (<see cref="InputManager.MouseDelta"/>),
    /// with the pointer moved by the same amount.</summary>
    public static void Look(float dx, float dy)
    {
        InputManager.InjectLook(dx, dy);
        Touch();
    }

    public static void ButtonDown(MouseButton button = MouseButton.Left)
    {
        s_buttons.Add(button);
        var p = InputManager.RawMousePosition;
        InputManager.InjectRaw(new RawInputEvent { Kind = RawInputKind.MouseDown, Button = button, X = p.X, Y = p.Y });
        Touch();
    }

    public static void ButtonUp(MouseButton button = MouseButton.Left)
    {
        s_buttons.Remove(button);
        var p = InputManager.RawMousePosition;
        InputManager.InjectRaw(new RawInputEvent { Kind = RawInputKind.MouseUp, Button = button, X = p.X, Y = p.Y });
        Touch();
    }

    /// <summary>Wheel notches (+ = away from the user / scroll up, as <see cref="InputManager.ConsumeWheelDelta"/> reports).</summary>
    public static void Wheel(float dy, float dx = 0)
    {
        var p = InputManager.RawMousePosition;
        InputManager.InjectRaw(new RawInputEvent { Kind = RawInputKind.Wheel, X = p.X, Y = p.Y, Dx = dx, Dy = dy });
        Touch();
    }

    /// <summary>Every injected key and button up.</summary>
    public static void ReleaseAll()
    {
        foreach (var k in s_keys.ToArray())
            KeyUp(k);
        foreach (var b in s_buttons.ToArray())
            ButtonUp(b);
    }

    /// <summary>An eval that timed out: the keys it pressed and never released go up.</summary>
    internal static void ReleaseOwnedBy(EvalJob job)
    {
        foreach (var (k, owner) in s_keyOwner.ToArray())
        if (owner == job)
            KeyUp(k);
    }

    private static Vector2 ToWindow(float x, float y) => InputManager.Routed ? new Vector2(x, y) + InputManager.RouteOrigin : new Vector2(x, y);

    private static void Touch() => InputManager.VirtualInputUntil(s_keys.Count > 0 || s_buttons.Count > 0);

    /// <summary>A key by name: engine names (<c>W</c>, <c>Space</c>, <c>ShiftLeft</c>, <c>F12</c>), DOM codes (<c>KeyW</c>,
    /// <c>Digit1</c>, <c>ArrowLeft</c>, <c>Numpad0</c>) and short forms (<c>shift</c>, <c>ctrl</c>, <c>alt</c>, <c>cmd</c>,
    /// <c>esc</c>, <c>return</c>, <c>1</c>…<c>9</c>).</summary>
    public static Key ParseKey(string name)
    {
        var s = name.Trim();
        if (s.StartsWith("Key", StringComparison.Ordinal) && s.Length == 4)
            s = s[3..];
        else if (s.StartsWith("Digit", StringComparison.Ordinal) && s.Length == 6)
            s = "Number" + s[5];
        else if (s.StartsWith("Numpad", StringComparison.Ordinal) && s.Length == 7 && char.IsDigit(s[6]))
            s = "Keypad" + s[6];
        else if (s.StartsWith("Arrow", StringComparison.Ordinal))
            s = s[5..];
        else if (s.Length == 1 && char.IsDigit(s[0]))
            s = "Number" + s;
        s = s.ToLowerInvariant() switch
        {
            "shift" => "ShiftLeft",
            "ctrl" or "control" or "controlleft" => "ControlLeft",
            "controlright" => "ControlRight",
            "alt" or "option" => "AltLeft",
            "cmd" or "meta" or "super" or "metaleft" => "SuperLeft",
            "metaright" => "SuperRight",
            "esc" => "Escape",
            "return" => "Enter",
            "spacebar" or " " => "Space",
            "backquote" or "`" => "GraveAccent",
            "del" => "Delete",
            _ => s,
        };
        if (Enum.TryParse<Key>(s, ignoreCase: true, out var k) && Enum.IsDefined(k))
            return k;
        throw new ArgumentException($"unknown key '{name}' (engine names: W, Space, ShiftLeft, F12…; DOM codes: KeyW, Digit1, ArrowLeft…)");
    }

    public static MouseButton ParseButton(string? name) => (name ?? "left").Trim().ToLowerInvariant() switch
    {
        "left" or "l" or "0" or "" => MouseButton.Left,
        "right" or "r" or "2" => MouseButton.Right,
        "middle" or "m" or "1" => MouseButton.Middle,
        _ => throw new ArgumentException($"unknown mouse button '{name}' (left, right, middle)"),
    };
}

/// <summary>
/// The text form of <see cref="VirtualInput"/> for HTTP (<c>POST /input</c>), the CLI (<c>tools/bdv input</c>) and evals
/// (<see cref="EvalApi.Act"/>): statements separated by <c>;</c> or new lines, run in order over frames.
/// <code>
/// hold W 2s; turn 30; press Space; look 120 -40; click 640 360 right; type hello; wheel -2; wait 10f; walkto 4 -12
/// </code>
/// <list type="table">
/// <item><term>down / up &lt;key&gt;[,key…]</term><description>keys down / up</description></item>
/// <item><term>press &lt;key&gt; [frames]</term><description>down, N frames (default 1), up</description></item>
/// <item><term>hold &lt;key&gt;[,key…] &lt;time&gt;</term><description>down for a game time (<c>2s</c>, <c>0.5</c>) or frames (<c>90f</c>), up</description></item>
/// <item><term>look &lt;dx&gt; &lt;dy&gt;</term><description>relative mouse motion (pixels; mouse look)</description></item>
/// <item><term>turn &lt;yaw°&gt; [pitch°]</term><description>turn the camera by degrees through mouse look (+ = right / up), closed loop</description></item>
/// <item><term>walkto &lt;x&gt; &lt;z&gt; [within]</term><description>hold W and steer with the mouse until the camera is within the distance (default 0.5)</description></item>
/// <item><term>move &lt;x&gt; &lt;y&gt;</term><description>pointer to viewport pixels</description></item>
/// <item><term>click [x y] [left|right|middle]</term><description>press, one frame, release (at x y when given)</description></item>
/// <item><term>mousedown / mouseup [button]</term><description>a button down / up</description></item>
/// <item><term>wheel &lt;dy&gt; [dx]</term><description>wheel notches</description></item>
/// <item><term>type &lt;text…&gt;</term><description>characters (the rest of the statement)</description></item>
/// <item><term>wait &lt;time&gt;</term><description>game time (<c>1s</c>) or frames (<c>30f</c>)</description></item>
/// <item><term>release</term><description>everything injected up</description></item>
/// </list>
/// </summary>
public static class InputScript
{
    public static async Task<object?> RunAsync(string script)
    {
        int steps = 0;
        var log = new List<string>();
        foreach (var raw in script.Split(new[] { ';', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//"))
                continue;
            int sp = line.IndexOf(' ');
            string verb = (sp < 0 ? line : line[..sp]).ToLowerInvariant();
            string rest = sp < 0 ? "" : line[(sp + 1)..].Trim();
            var a = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            float F(int i) => float.Parse(a[i], CultureInfo.InvariantCulture);
            switch (verb)
            {
                case "down":
                    foreach (var k in Keys(a, 0))
                        VirtualInput.KeyDown(k);
                    break;
                case "up":
                    foreach (var k in Keys(a, 0))
                        VirtualInput.KeyUp(k);
                    break;
                case "press":
                    await EvalApi.Press(VirtualInput.ParseKey(a[0]), a.Length > 1 ? int.Parse(a[1].TrimEnd('f')) : 1);
                    break;
                case "hold":
                    {
                        if (a.Length < 2)
                            throw new FormatException("hold <key>[,key…] <time> — e.g. hold W 2s");
                        var keys = Keys(a, 0);
                        foreach (var k in keys)
                            VirtualInput.KeyDown(k);
                        try
                        {
                            await WaitFor(a[1]);
                        }
                        finally { foreach (var k in keys) VirtualInput.KeyUp(k); }
                        break;
                    }
                case "look":
                    VirtualInput.Look(F(0), a.Length > 1 ? F(1) : 0);
                    await EvalApi.Frames(1);
                    break;
                case "turn":
                    log.Add($"turned {await EvalApi.Turn(F(0), a.Length > 1 ? F(1) : 0):0.##}°");
                    break;
                case "walkto":
                    {
                        var r = await EvalApi.WalkTo(new Vector3(F(0), 0, F(1)), a.Length > 2 ? F(2) : 0.5f);
                        log.Add(r.ToString());
                        break;
                    }
                case "move":
                    VirtualInput.MouseMove(F(0), F(1));
                    break;
                case "click":
                    {
                        int bi = 0;
                        if (a.Length >= 2 && float.TryParse(a[0], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                        {
                            VirtualInput.MouseMove(F(0), F(1));
                            bi = 2;
                        }
                        await EvalApi.Click(VirtualInput.ParseButton(a.Length > bi ? a[bi] : null));
                        break;
                    }
                case "mousedown":
                    VirtualInput.ButtonDown(VirtualInput.ParseButton(a.Length > 0 ? a[0] : null));
                    break;
                case "mouseup":
                    VirtualInput.ButtonUp(VirtualInput.ParseButton(a.Length > 0 ? a[0] : null));
                    break;
                case "wheel":
                    VirtualInput.Wheel(F(0), a.Length > 1 ? F(1) : 0);
                    break;
                case "type":
                    VirtualInput.Text(rest);
                    break;
                case "wait":
                    await WaitFor(a.Length > 0 ? a[0] : "1f");
                    break;
                case "release":
                    VirtualInput.ReleaseAll();
                    break;
                default:
                    throw new FormatException($"unknown input step '{verb}' (down up press hold look turn walkto move click mousedown mouseup wheel type wait release)");
            }
            steps++;
        }
        await EvalApi.Frames(1);   // the last step reaches the game before the reply
        return log.Count > 0 ? new
        {
            steps,
            log
        } : new
        {
            steps
        };
    }

    private static List<Key> Keys(string[] a, int i)
    {
        if (a.Length <= i)
            throw new FormatException("a key is missing");
        return a[i].Split(',', '+').Where(s => s.Length > 0).Select(VirtualInput.ParseKey).ToList();
    }

    /// <summary><c>2s</c> / <c>0.5</c> = game seconds, <c>90f</c> = frames, <c>300ms</c> = game milliseconds.</summary>
    internal static Task WaitFor(string d)
    {
        d = d.Trim().ToLowerInvariant();
        if (d.EndsWith('f'))
            return EvalApi.Frames(int.Parse(d[..^1], CultureInfo.InvariantCulture));
        if (d.EndsWith("ms"))
            return EvalApi.Seconds(double.Parse(d[..^2], CultureInfo.InvariantCulture) / 1000);
        if (d.EndsWith('s'))
            d = d[..^1];
        return EvalApi.Seconds(double.Parse(d, CultureInfo.InvariantCulture));
    }
}

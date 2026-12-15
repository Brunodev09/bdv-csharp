using Silk.NET.Input;

namespace BdvEngine.Dom;

/// <summary>
/// Synthetic device input for tests, gates and automation: the events go through the engine's input path exactly like a
/// real mouse / keyboard (InputManager state + the DOM's ordered event queue), and are turned into DOM events on the next
/// DOM tick. Coordinates are viewport CSS px.
/// </summary>
public static class SimulatedInput
{
    private static void Raw(RawInputEvent e) => DOM.Input.Inject(e);
    private static float _x = -1, _y = -1;   // the simulated pointer (events are processed on the next DOM tick)

    public static void mouseMove(double x, double y)
    {
        _x = (float)x;
        _y = (float)y;
        Raw(new RawInputEvent { Kind = RawInputKind.MouseMove, X = _x, Y = _y });
    }

    /// <summary>Press a button (0 = left, 1 = middle, 2 = right) at the current pointer position.</summary>
    public static void mouseDown(int button = 0) => Raw(new RawInputEvent { Kind = RawInputKind.MouseDown, Button = Btn(button), X = _x, Y = _y });
    public static void mouseUp(int button = 0) => Raw(new RawInputEvent { Kind = RawInputKind.MouseUp, Button = Btn(button), X = _x, Y = _y });

    /// <summary>Move to (x, y), press and release.</summary>
    public static void click(double x, double y, int button = 0)
    {
        mouseMove(x, y);
        Raw(new RawInputEvent { Kind = RawInputKind.MouseDown, Button = Btn(button), X = (float)x, Y = (float)y });
        Raw(new RawInputEvent { Kind = RawInputKind.MouseUp, Button = Btn(button), X = (float)x, Y = (float)y });
    }

    /// <summary>Click the centre of an element's border box.</summary>
    public static void click(Element e, int button = 0)
    {
        var r = e.getBoundingClientRect();
        click(r.x + r.width / 2, r.y + r.height / 2, button);
    }

    /// <summary>Wheel notches (positive = scroll down / content moves up, like deltaY &gt; 0).</summary>
    public static void wheel(double notchesY, double notchesX = 0) => Raw(new RawInputEvent { Kind = RawInputKind.Wheel, X = _x, Y = _y, Dx = (float)-notchesX, Dy = (float)-notchesY });

    public static void keyDown(Key key) => Raw(new RawInputEvent { Kind = RawInputKind.KeyDown, Key = key });
    public static void keyUp(Key key) => Raw(new RawInputEvent { Kind = RawInputKind.KeyUp, Key = key });
    public static void press(Key key)
    {
        keyDown(key);
        keyUp(key);
    }

    /// <summary>Type text into the focused field (character events, like an IME-less keyboard).</summary>
    public static void type(string text)
    {
        foreach (var c in text)
            Raw(new RawInputEvent { Kind = RawInputKind.Char, Char = c });
    }

    private static MouseButton Btn(int b) => b switch { 1 => MouseButton.Middle, 2 => MouseButton.Right, _ => MouseButton.Left };
}

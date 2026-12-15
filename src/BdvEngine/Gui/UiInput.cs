namespace BdvEngine.Gui;

/// <summary>Navigation keys the UI reacts to (pressed this frame).</summary>
[Flags]
public enum UiKeys : ushort
{
    None = 0, Escape = 1, Tab = 2, Enter = 4, Space = 8, Up = 16, Down = 32, Left = 64, Right = 128,
}

/// <summary>
/// One frame of input for <see cref="Root"/>. The normal entry points read it from
/// <see cref="InputManager"/>; tests and scripted demos build it by hand and call
/// <see cref="Root.Update(in UiInput, float, int, int, Camera?)"/> — that is how the gate drives
/// drag &amp; drop without a mouse.
/// <code>
/// var inp = new UiInput { MouseX = 300, MouseY = 200, Left = true, Shift = true };
/// root.Update(inp, 1 / 60f, 1600, 900);
/// </code>
/// Coordinates are window pixels (divided by the canvas scale internally).
/// </summary>
public struct UiInput
{
    public float MouseX, MouseY;
    public bool Left, Right, Middle;
    /// <summary>Wheel notches this frame (positive = up). Only honoured by the injected path; the
    /// live path consumes InputManager's wheel only when a scrollable box is under the cursor.</summary>
    public float Wheel;
    public bool Shift, Ctrl, Alt;
    public UiKeys Pressed;

    public UiInput(float x, float y, bool left = false, bool right = false)
    {
        MouseX = x;
        MouseY = y;
        Left = left;
        Right = right;
        Middle = false;
        Wheel = 0;
        Shift = Ctrl = Alt = false;
        Pressed = UiKeys.None;
    }

    /// <summary>Snapshot the engine's live input (wheel excluded — see <see cref="Wheel"/>).</summary>
    public static UiInput FromInputManager()
    {
        var m = InputManager.GetMousePosition();
        var i = new UiInput
        {
            MouseX = m.X,
            MouseY = m.Y,
            Left = InputManager.IsLeftDown,
            Right = InputManager.IsRightDown,
            Shift = InputManager.IsKeyDown(Key.ShiftLeft) || InputManager.IsKeyDown(Key.ShiftRight),
            Ctrl = InputManager.IsKeyDown(Key.ControlLeft) || InputManager.IsKeyDown(Key.ControlRight)
                || InputManager.IsKeyDown(Key.SuperLeft) || InputManager.IsKeyDown(Key.SuperRight),
            Alt = InputManager.IsKeyDown(Key.AltLeft) || InputManager.IsKeyDown(Key.AltRight),
        };
        if (InputManager.WasKeyPressed(Key.Escape))
            i.Pressed |= UiKeys.Escape;
        if (InputManager.WasKeyPressed(Key.Tab))
            i.Pressed |= UiKeys.Tab;
        if (InputManager.WasKeyPressed(Key.Enter) || InputManager.WasKeyPressed(Key.KeypadEnter))
            i.Pressed |= UiKeys.Enter;
        if (InputManager.WasKeyPressed(Key.Space))
            i.Pressed |= UiKeys.Space;
        if (InputManager.WasKeyPressed(Key.Up))
            i.Pressed |= UiKeys.Up;
        if (InputManager.WasKeyPressed(Key.Down))
            i.Pressed |= UiKeys.Down;
        if (InputManager.WasKeyPressed(Key.Left))
            i.Pressed |= UiKeys.Left;
        if (InputManager.WasKeyPressed(Key.Right))
            i.Pressed |= UiKeys.Right;
        return i;
    }
}

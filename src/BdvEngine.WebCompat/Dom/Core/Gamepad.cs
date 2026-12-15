using Silk.NET.Input;

namespace BdvEngine.Dom;

/// <summary>The Gamepad API (<c>navigator.getGamepads()</c>) over the engine's Silk gamepads, in the W3C "standard" mapping:
/// buttons 0 A · 1 B · 2 X · 3 Y · 4 LB · 5 RB · 6 LT · 7 RT · 8 Back · 9 Start · 10 L3 · 11 R3 · 12–15 D-pad up / down /
/// left / right · 16 Home; axes 0 / 1 left stick x / y, 2 / 3 right stick x / y (+y = down). Like Chrome, the list has four
/// slots with <c>null</c> for an empty one, and each call returns a fresh snapshot.</summary>
public sealed class Gamepad
{
    public string id { get; internal set; } = "";
    public int index
    {
        get; internal set;
    }
    public bool connected
    {
        get; internal set;
    }
    public string mapping => "standard";
    public double timestamp
    {
        get; internal set;
    }
    public List<double> axes { get; } = new() { 0, 0, 0, 0 };
    public List<GamepadButton> buttons { get; } = new();
    /// <summary>Rumble is not implemented: <c>null</c>, as in browsers without haptics.</summary>
    public object? vibrationActuator => null;

    // Silk ButtonName → standard index (triggers 6 / 7 come from the trigger axes)
    private static readonly int[] StandardIndex = { 0, 1, 2, 3, 4, 5, 8, 9, 16, 10, 11, 12, 15, 13, 14 };

    internal static List<Gamepad?> Snapshot()
    {
        var list = new List<Gamepad?> { null, null, null, null };
        var ctx = InputManager.Context;
        if (ctx == null)
            return list;
        foreach (var pad in ctx.Gamepads)
        {
            if (!pad.IsConnected || pad.Index < 0 || pad.Index >= list.Count)
                continue;
            var g = new Gamepad { id = string.IsNullOrEmpty(pad.Name) ? "Gamepad" : pad.Name, index = pad.Index, connected = true, timestamp = JsTime() };
            for (int i = 0; i < 17; i++)
                g.buttons.Add(new GamepadButton());
            foreach (var b in pad.Buttons)
            {
                int n = (int)b.Name;
                if (n < 0 || n >= StandardIndex.Length)
                    continue;
                var gb = g.buttons[StandardIndex[n]];
                gb.pressed = gb.touched = b.Pressed;
                gb.value = b.Pressed ? 1 : 0;
            }
            for (int t = 0; t < 2 && t < pad.Triggers.Count; t++)
            {
                var gb = g.buttons[6 + t];
                double v = Math.Clamp(pad.Triggers[t].Position, 0, 1);
                gb.value = v;
                gb.pressed = v > 0.12;
                gb.touched = v > 0;
            }
            for (int s = 0; s < 2 && s < pad.Thumbsticks.Count; s++)
            {
                g.axes[s * 2] = pad.Thumbsticks[s].X;
                g.axes[s * 2 + 1] = pad.Thumbsticks[s].Y;
            }
            list[pad.Index] = g;
        }
        return list;
    }

    private static double JsTime() => BdvEngine.Js.JsDate.performanceNow();
}

/// <summary>One button of a <see cref="Gamepad"/>: <c>pressed</c>, <c>touched</c>, <c>value</c> (0..1; analog for the triggers).</summary>
public sealed class GamepadButton
{
    public bool pressed
    {
        get; internal set;
    }
    public bool touched
    {
        get; internal set;
    }
    public double value
    {
        get; internal set;
    }
}

namespace BdvEngine;

/// <summary>One input event delivered to <see cref="NodeScript.OnInput"/> / <see cref="NodeScript.OnUnhandledInput"/>.
/// (2026-11-17: the base lives in BdvEngine.Core so the scene tree can dispatch events without the input devices; the key,
/// mouse and pad events and the action map are BdvEngine's Project/Input.cs.)</summary>
public abstract class InputEvent
{
    /// <summary>True once a handler called <c>SetInputAsHandled()</c>: later handlers don't see it.</summary>
    public bool Handled
    {
        get; private set;
    }
    internal void MarkHandled() => Handled = true;

    /// <summary>Pressed (or moved into its active range) by this event.</summary>
    public virtual bool IsPressed => false;
    /// <summary>A key auto-repeat.</summary>
    public virtual bool IsEcho => false;
    /// <summary>A pointer move (never "released").</summary>
    public virtual bool IsMotion => false;

    /// <summary>The action map's matcher (BdvEngine's <c>Input</c> installs it): does an event match an action's bindings?</summary>
    internal static Func<InputEvent, string, bool>? Matcher;

    /// <summary>Does this event match one of the bindings of <paramref name="action"/>?</summary>
    public bool IsAction(string action) => Matcher?.Invoke(this, action) ?? false;
    /// <summary>Is this the press of <paramref name="action"/> (not an echo)?</summary>
    public bool IsActionPressed(string action) => IsPressed && !IsEcho && IsAction(action);
    /// <summary>Is this the release of <paramref name="action"/>?</summary>
    public bool IsActionReleased(string action) => !IsPressed && !IsMotion && IsAction(action);
}

using System.Numerics;

namespace BdvEngine;

/// <summary>
/// A scene's <c>Input</c>: the keyboard and pointer, through the engine's <see cref="InputManager"/>. A scene hears
/// nothing while a scene above it takes the input (<see cref="GameScene.CapturesInput"/>), and no pointer presses
/// while the pointer is over a scene above's UI, or over any UI (a click on a button is not a click in the world).
/// <code>
/// if (Input.WasPressed(Key.Space))
///     Jump();
/// if (Input.WasClicked())
///     Select(Input.PointerWorld2D);
/// </code>
/// </summary>
public sealed class SceneInput
{
    private readonly SceneManager _scenes;
    private readonly Camera _camera;

    internal SceneInput(SceneManager scenes, Camera camera)
    {
        _scenes = scenes;
        _camera = camera;
    }

    /// <summary>A scene above takes the keyboard (or this scene is not active).</summary>
    public bool KeyboardBlocked
    {
        get; private set;
    }

    /// <summary>A scene above takes the pointer (or this scene is not active).</summary>
    public bool PointerBlocked
    {
        get; private set;
    }

    /// <summary>Is <paramref name="key"/> held?</summary>
    public bool IsDown(Key key) => !KeyboardBlocked && InputManager.IsKeyDown(key);

    /// <summary>Was <paramref name="key"/> pressed this frame, and not taken by the UI (a text field, a focused
    /// button)?</summary>
    public bool WasPressed(Key key) => !KeyboardBlocked && InputManager.WasKeyPressedForGame(key);

    /// <summary>The pointer in window pixels (readable even when blocked: for hover visuals).</summary>
    public Vector2 Pointer => InputManager.GetMousePosition();

    /// <summary>The pointer in world units, for a 2D (orthographic) camera.</summary>
    public Vector2 PointerWorld2D
        => _camera.ScreenToWorld(Pointer.X, Pointer.Y, _scenes.ViewportWidth, _scenes.ViewportHeight);

    /// <summary>The ray from the camera through the pointer, for picking in 3D (<c>World.Pick(ray)</c>).</summary>
    public Ray PointerRay => _camera.ScreenRay(Pointer.X, Pointer.Y, _scenes.ViewportWidth, _scenes.ViewportHeight);

    /// <summary>How far the mouse moved this frame, in pixels (zero when blocked).</summary>
    public Vector2 MouseDelta => PointerBlocked ? Vector2.Zero : InputManager.MouseDelta;

    /// <summary>Is <paramref name="button"/> held over the world (not over UI)?</summary>
    public bool IsPointerDown(MouseButton button = MouseButton.Left)
    {
        if (!PointerReachesWorld())
            return false;
        return button switch
        {
            MouseButton.Left => InputManager.IsLeftDown,
            MouseButton.Right => InputManager.IsRightDown,
            MouseButton.Middle => InputManager.IsMiddleDown,
            _ => false,
        };
    }

    /// <summary>Was <paramref name="button"/> pressed over the world (not over UI) this frame?</summary>
    public bool WasClicked(MouseButton button = MouseButton.Left)
        => PointerReachesWorld() && InputManager.WasMousePressed(button);

    /// <summary>Was <paramref name="button"/> released this frame (wherever the pointer is, so a drag always
    /// ends)?</summary>
    public bool WasReleased(MouseButton button = MouseButton.Left)
        => !PointerBlocked && InputManager.WasMouseReleased(button);

    /// <summary>The wheel notches since the last read (positive = up), taken so nothing else scrolls with them; zero
    /// when blocked.</summary>
    public float ConsumeWheel() => PointerBlocked ? 0f : InputManager.ConsumeWheelDelta();

    internal void SetBlocked(bool keyboard, bool pointer)
    {
        KeyboardBlocked = keyboard;
        PointerBlocked = pointer;
    }

    private bool PointerReachesWorld() => !PointerBlocked && !InputManager.UiWantsMouse;
}

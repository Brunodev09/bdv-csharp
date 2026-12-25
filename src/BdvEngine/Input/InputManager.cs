using System.Numerics;
using Silk.NET.Input;
using SilkKey = Silk.NET.Input.Key;

namespace BdvEngine;

public sealed class MouseContext
{
    public bool LeftDown
    {
        get;
    }
    public bool RightDown
    {
        get;
    }
    public Vector2 Position
    {
        get;
    }

    public MouseContext(bool leftDown, bool rightDown, Vector2 position)
    {
        LeftDown = leftDown;
        RightDown = rightDown;
        Position = position;
    }
}

public static class InputManager
{
    private static IInputContext? _input;
    private static readonly HashSet<Key> _keysDown = new(); // BdvEngine.Key
    private static readonly HashSet<Key> _pressedThisFrame = new();
    private static readonly System.Text.StringBuilder _typedChars = new();

    private static float _mouseX, _mouseY;
    private static bool _leftDown, _rightDown, _middleDown;
    private static float _wheelDelta;
    private static Vector2 _mouseDelta;
    private static bool _haveMouse;
    private static readonly HashSet<MouseButton> _mousePressed = new(), _mouseReleased = new();
    private static bool _cursorLocked;

    /// <summary>The Silk input context (keyboards, mice, gamepads) — read by the action map (<see cref="Input"/>).</summary>
    internal static IInputContext? Context => _input;

    // [malleus-sweep] REQUESTS #51/#101: what Initialize subscribed, so Shutdown can take it off again. Silk's GLFW input keeps every
    // window's event subscribers in a process-wide table: a hosted run (live host) that left its handlers on its keyboard and
    // mouse kept its whole collectible load context (engine copy, game, world) alive after it ended.
    private static readonly List<Action> _unsubscribe = new();

    /// <summary>[2026-12-13] The real keyboard and mouse are not heard (an automated run — a playtest — drives the game by injection,
    /// <see cref="InjectRaw"/>, and a visible test window that takes the focus while someone types elsewhere must not take their keys:
    /// an 'e' typed into another app rang a proclamation's bell). Closing the window is the OS's and still works.</summary>
    public static bool IgnoreDevices;

    public static void Initialize(IInputContext input)
    {
        _input = input;

        foreach (var kb in input.Keyboards)
        {
            Action<IKeyboard, Silk.NET.Input.Key, int> down = (_, key, _) =>
            {
                if (IgnoreDevices) return;
                FrameLog.Mark(FrameLog.P.InputEvent);
                var k = (Key)key;
                bool first = _keysDown.Add(k);
                if (first)
                    _pressedThisFrame.Add(k);
                Raw(new RawInputEvent { Kind = RawInputKind.KeyDown, Key = k, Repeat = !first });
            };
            Action<IKeyboard, Silk.NET.Input.Key, int> up = (_, key, _) => { if (IgnoreDevices) return; _keysDown.Remove((Key)key); Raw(new RawInputEvent { Kind = RawInputKind.KeyUp, Key = (Key)key }); };
            Action<IKeyboard, char> chr = (_, c) => { if (IgnoreDevices) return; _typedChars.Append(c); Raw(new RawInputEvent { Kind = RawInputKind.Char, Char = c }); };
            kb.KeyDown += down;
            kb.KeyUp += up;
            kb.KeyChar += chr;
            var k0 = kb;
            lock (_unsubscribe)
                _unsubscribe.Add(() => { k0.KeyDown -= down; k0.KeyUp -= up; k0.KeyChar -= chr; });
        }

        foreach (var mouse in input.Mice)
        {
            Action<IMouse, System.Numerics.Vector2> move = (_, pos) =>
            {
                if (IgnoreDevices) return;
                // Deltas come from consecutive positions; in locked (raw) mode the position is
                // unbounded, so this keeps working when the cursor can't hit a screen edge.
                if (MapWindowPoint != null)
                    pos = MapWindowPoint(pos);   // [live] the visible window letterboxes the target
                if (_haveMouse)
                    _mouseDelta += new Vector2(pos.X - _mouseX, pos.Y - _mouseY);
                _haveMouse = true;
                _mouseX = pos.X;
                _mouseY = pos.Y;
                Raw(new RawInputEvent { Kind = RawInputKind.MouseMove, X = pos.X, Y = pos.Y });
            };
            // Silk's button type stops here: everything past the device callback uses BdvEngine.MouseButton
            // (same values, so the cast is free).
            Action<IMouse, Silk.NET.Input.MouseButton> mdown = (_, silkButton) =>
            {
                if (IgnoreDevices)
                    return;
                var btn = (MouseButton)silkButton;
                FrameLog.Mark(FrameLog.P.InputEvent);
                if (btn == MouseButton.Left)
                    _leftDown = true;
                else if (btn == MouseButton.Right)
                    _rightDown = true;
                else if (btn == MouseButton.Middle)
                    _middleDown = true;
                _mousePressed.Add(btn);
                Raw(new RawInputEvent { Kind = RawInputKind.MouseDown, Button = btn, X = _mouseX, Y = _mouseY });
                Message.Send("MOUSE_DOWN", typeof(InputManager),
                    new MouseContext(_leftDown, _rightDown, GetMousePosition()));
            };
            Action<IMouse, Silk.NET.Input.MouseButton> mup = (_, silkButton) =>
            {
                if (IgnoreDevices)
                    return;
                var btn = (MouseButton)silkButton;
                if (btn == MouseButton.Left)
                    _leftDown = false;
                else if (btn == MouseButton.Right)
                    _rightDown = false;
                else if (btn == MouseButton.Middle)
                    _middleDown = false;
                _mouseReleased.Add(btn);
                Raw(new RawInputEvent { Kind = RawInputKind.MouseUp, Button = btn, X = _mouseX, Y = _mouseY });
                Message.Send("MOUSE_UP", typeof(InputManager),
                    new MouseContext(_leftDown, _rightDown, GetMousePosition()));
            };
            Action<IMouse, ScrollWheel> scroll = (_, wheel) =>
            {
                if (IgnoreDevices) return;
                _wheelDelta += wheel.Y;
                Raw(new RawInputEvent { Kind = RawInputKind.Wheel, X = _mouseX, Y = _mouseY, Dx = wheel.X, Dy = wheel.Y });
            };
            mouse.MouseMove += move;
            mouse.MouseDown += mdown;
            mouse.MouseUp += mup;
            mouse.Scroll += scroll;
            var m0 = mouse;
            lock (_unsubscribe)
                _unsubscribe.Add(() => { m0.MouseMove -= move; m0.MouseDown -= mdown; m0.MouseUp -= mup; m0.Scroll -= scroll; });
        }
    }

    public static bool IsKeyDown(Key key) => _keysDown.Contains(key) && (!Routed || RouteKeyboard);
    /// <summary>True only on the frame the key transitioned from up to down. Cleared
    /// at the end of each engine update via <see cref="EndFrame"/>.</summary>
    public static bool WasKeyPressed(Key key) => _pressedThisFrame.Contains(key) && (!Routed || RouteKeyboard);

    /// <summary>Drain the typed-character buffer (for text input fields). Returns the
    /// string of printable chars typed since the last call, then clears it.</summary>
    public static string ConsumeTypedString()
    {
        if (_typedChars.Length == 0)
            return "";
        if (Routed && !RouteKeyboard)
        {
            _typedChars.Clear();
            return "";
        }   // [editor] typing belongs to an editor panel
        var s = _typedChars.ToString();
        _typedChars.Clear();
        return s;
    }

    private static string _cursorShape = "default";

    /// <summary>The mouse cursor's shape, by CSS name: <c>"default"</c>, <c>"pointer"</c> (hand), <c>"text"</c> (I-beam),
    /// <c>"crosshair"</c>, <c>"ew-resize"</c>, <c>"ns-resize"</c>, <c>"grab"</c>, <c>"none"</c> (hidden). Setting the same
    /// value again costs nothing, so a game can set it every frame (DOM <c>element.style.cursor</c>).</summary>
    public static string CursorShape
    {
        get => _cursorShape;
        set
        {
            value ??= "default";
            if (value == _cursorShape)
                return;
            _cursorShape = value;
            try
            {
                if (_input == null || _input.Mice.Count == 0 || _cursorLocked)
                    return;
                var cur = _input.Mice[0].Cursor;
                cur.CursorMode = value == "none" ? CursorMode.Hidden : CursorMode.Normal;
                cur.StandardCursor = value switch
                {
                    "pointer" or "grab" or "grabbing" or "move" => StandardCursor.Hand,
                    "text" or "vertical-text" => StandardCursor.IBeam,
                    "crosshair" => StandardCursor.Crosshair,
                    "ew-resize" or "col-resize" or "e-resize" or "w-resize" => StandardCursor.HResize,
                    "ns-resize" or "row-resize" or "n-resize" or "s-resize" => StandardCursor.VResize,
                    _ => StandardCursor.Default,
                };
            }
            catch { }
        }
    }

    public static float ConsumeWheelDelta()
    {
        var d = _wheelDelta;
        _wheelDelta = 0f;
        return Routed && !RouteMouse ? 0f : d;   // [editor] the wheel scrolled an editor panel
    }

    /// <summary>Called by the engine at the end of each Update tick. Clears edge state
    /// so WasKeyPressed only fires on the actual transition frame.</summary>
    public static void EndFrame()
    {
        _pressedThisFrame.Clear();
        _consumed.Clear();
        _frame++;
        _mousePressed.Clear();
        _mouseReleased.Clear();
        _mouseDelta = Vector2.Zero;
    }

    /// <summary>Mouse movement in pixels since the last frame (x right, y down). Works both with a
    /// free cursor and while <see cref="CursorLocked"/> — the input for mouse-look.</summary>
    public static Vector2 MouseDelta => Routed && !RouteMouse ? Vector2.Zero : _mouseDelta;

    /// <summary>True only on the frame the button went down / came up (like <see cref="WasKeyPressed"/>).</summary>
    public static bool WasMousePressed(MouseButton button) => _mousePressed.Contains(button) && (!Routed || RouteMouse);
    public static bool WasMouseReleased(MouseButton button) => _mouseReleased.Contains(button) && (!Routed || RouteMouse);

    /// <summary>Migration overload: game code passing Silk's button type. Prefer <see cref="BdvEngine.MouseButton"/>.</summary>
    [Obsolete("Use BdvEngine.MouseButton (game code should not import Silk.NET.Input).")]
    public static bool WasMousePressed(Silk.NET.Input.MouseButton button) => WasMousePressed((MouseButton)button);

    /// <summary>Migration overload: game code passing Silk's button type. Prefer <see cref="BdvEngine.MouseButton"/>.</summary>
    [Obsolete("Use BdvEngine.MouseButton (game code should not import Silk.NET.Input).")]
    public static bool WasMouseReleased(Silk.NET.Input.MouseButton button) => WasMouseReleased((MouseButton)button);
    public static bool WasLeftClicked => _mousePressed.Contains(MouseButton.Left) && (!Routed || RouteMouse);
    public static bool WasRightClicked => _mousePressed.Contains(MouseButton.Right) && (!Routed || RouteMouse);
    public static bool IsMiddleDown => _middleDown && (!Routed || RouteMouse);

    /// <summary>
    /// Pointer lock (the browser's <c>requestPointerLock</c>): hides the cursor and lets it move
    /// without limit, so <see cref="MouseDelta"/> keeps reporting motion for first-person look.
    /// Setting false gives the cursor back. Ignored without a mouse (headless runs).
    /// </summary>
    public static bool CursorLocked
    {
        get => _cursorLocked;
        set
        {
            if (_input == null)
            {
                _cursorLocked = value;
                return;
            }
            foreach (var mouse in _input.Mice)
            {
                var cursor = mouse.Cursor;
                if (value)
                    cursor.CursorMode = cursor.IsSupported(CursorMode.Raw) ? CursorMode.Raw : CursorMode.Disabled;
                else
                    cursor.CursorMode = CursorMode.Normal;
            }
            _cursorLocked = value;
            _haveMouse = false;          // the first position after a mode switch is a jump, not motion
            _mouseDelta = Vector2.Zero;
        }
    }

    /// <summary>True when an overlay (an ImGui panel, an editor gizmo drag) owns the pointer this
    /// frame. Camera controllers and gameplay input should skip mouse handling when it's set,
    /// otherwise dragging a gizmo handle also orbits the camera. Set by the engine from ImGui's
    /// capture flags; one frame stale by construction, which is imperceptible.</summary>
    public static bool UiWantsMouse
    {
        get; internal set;
    }

    /// <summary>As <see cref="UiWantsMouse"/>, for typing — true while a text field has focus (an ImGui
    /// field, a game-UI field that called <see cref="ClaimKeyboard"/>, or <see cref="KeyboardClaimed"/>).
    /// Gameplay hotkeys should do nothing while it is set (or use <see cref="WasKeyPressedForGame"/>).</summary>
    public static bool UiWantsKeyboard
    {
        get => _engineKeyboard || KeyboardClaimed || _claimFrame >= _frame - 1;
        internal set => _engineKeyboard = value;
    }
    private static bool _engineKeyboard;
    private static long _frame, _claimFrame = long.MinValue;

    /// <summary>Sticky keyboard claim for embedded UIs: set it while your text field has focus, clear it
    /// when it loses focus. <see cref="UiWantsKeyboard"/> reports it.</summary>
    public static bool KeyboardClaimed
    {
        get; set;
    }

    /// <summary>Claim the keyboard for this frame and the next (call every frame a field is focused —
    /// the claim then also covers gameplay code that runs before the UI in the next frame).</summary>
    public static void ClaimKeyboard() => _claimFrame = _frame;

    private static readonly HashSet<Key> _consumed = new();

    /// <summary>Mark a key press as handled by the UI this frame (Escape closed a dialog, Enter submitted
    /// a field). Cleared at the end of the frame.</summary>
    public static void ConsumeKey(Key key) => _consumed.Add(key);

    /// <summary>Did the UI handle this key this frame?</summary>
    public static bool IsKeyConsumed(Key key) => _consumed.Contains(key);

    /// <summary>A key press meant for gameplay: pressed this frame, not consumed by the UI, and no UI
    /// text field owns the keyboard. Update the UI before gameplay so its consumption is known.</summary>
    public static bool WasKeyPressedForGame(Key key) => _pressedThisFrame.Contains(key) && !_consumed.Contains(key) && !UiWantsKeyboard && (!Routed || RouteKeyboard);

    public static Vector2 GetMousePosition() => Routed ? new(_mouseX - RouteOrigin.X, _mouseY - RouteOrigin.Y) : new(_mouseX, _mouseY);
    public static bool IsLeftDown => _leftDown && (!Routed || RouteMouse);
    public static bool IsRightDown => _rightDown && (!Routed || RouteMouse);

    // ── [editor] input routing ────────────────────────────────────────────────────────────────────
    // While the docked editor (BdvEngine.Editor.EditorShell) shows the game inside its Viewport panel, the
    // game sees input only through this gate: the mouse is relative to the viewport's top-left, and
    // buttons / wheel / keys arrive only while the viewport owns them (hovered / focused, game input mode).
    // Routed == false (no editor, or the editor hidden) leaves every getter above exactly as it was.

    /// <summary>[live] Maps a device mouse position (window points) to the game's coordinates. Set by a hosted run whose
    /// visible window shows the target letterboxed (tools/Live Presenter: scaled to fit, centred); null = identity.</summary>
    internal static Func<System.Numerics.Vector2, System.Numerics.Vector2>? MapWindowPoint;

    /// <summary>[editor] Input is routed through the editor's viewport this frame.</summary>
    internal static bool Routed;
    /// <summary>[editor] The game owns the mouse (buttons, wheel, delta) / the keyboard this frame.</summary>
    internal static bool RouteMouse = true, RouteKeyboard = true;
    /// <summary>[editor] Window position of the viewport's top-left: game mouse coordinates are relative to it.</summary>
    internal static Vector2 RouteOrigin;
    /// <summary>[editor] Unfiltered state for the editor's own shortcuts (F1 works whoever owns the keyboard).</summary>
    internal static bool IsKeyDownRaw(Key key) => _keysDown.Contains(key);
    internal static Vector2 RawMousePosition => new(_mouseX, _mouseY);

    // ── [dom] ordered raw input (the HTML DOM replays it as browser events, in order) ─────────────────────

    /// <summary>[dom] Every keyboard / mouse callback, in arrival order, with window coordinates (not routed).</summary>
    internal static event Action<RawInputEvent>? RawInput;
    /// <summary>A device event, unless the overlay console (<see cref="BdvEngine.Dev.DevConsole"/>) takes it (its toggle
    /// keys; the mouse over its window / typing in it while it is shown). Injected input (<see cref="InjectRaw"/>) is never filtered.</summary>
    private static void Raw(RawInputEvent e)
    {
        if (BdvEngine.Dev.DevConsole.Enabled && BdvEngine.Dev.DevConsole.FilterInput(e))
            return;
        if (BdvEngine.Dev.Rewind.Enabled && BdvEngine.Dev.Rewind.FilterInput(e))
            return;   // [rewind] F8, and every device event while a Rewind capture holds the game paused
        RawInput?.Invoke(e);
    }

    /// <summary>[dom] Synthesize input (tests, gates, automation): delivered like a real device event. Never filtered,
    /// except F12, which toggles the overlay console as a real one does (<c>--input "30:key F12"</c>).</summary>
    internal static void InjectRaw(RawInputEvent e)
    {
        if (e.Key == Key.F12 && (e.Kind is RawInputKind.KeyDown or RawInputKind.KeyUp)
            && BdvEngine.Dev.DevConsole.Enabled && BdvEngine.Dev.DevConsole.FilterInput(e))
            return;
        switch (e.Kind)
        {
            case RawInputKind.MouseMove:
                _mouseX = e.X;
                _mouseY = e.Y;
                _haveMouse = true;
                break;
            case RawInputKind.MouseDown:
                _mouseX = e.X;
                _mouseY = e.Y;
                if (e.Button == MouseButton.Left)
                    _leftDown = true;
                else if (e.Button == MouseButton.Right)
                    _rightDown = true;
                else if (e.Button == MouseButton.Middle)
                    _middleDown = true;
                _mousePressed.Add(e.Button);
                break;
            case RawInputKind.MouseUp:
                _mouseX = e.X;
                _mouseY = e.Y;
                if (e.Button == MouseButton.Left)
                    _leftDown = false;
                else if (e.Button == MouseButton.Right)
                    _rightDown = false;
                else if (e.Button == MouseButton.Middle)
                    _middleDown = false;
                _mouseReleased.Add(e.Button);
                break;
            case RawInputKind.KeyDown:
                e.Repeat = !_keysDown.Add(e.Key);
                if (!e.Repeat)
                    _pressedThisFrame.Add(e.Key);
                break;
            case RawInputKind.KeyUp:
                _keysDown.Remove(e.Key);
                break;
            case RawInputKind.Char:
                _typedChars.Append((char)e.Char);
                break;
            case RawInputKind.Wheel:
                _wheelDelta += e.Dy;
                break;
        }
        RawInput?.Invoke(e);
    }

    /// <summary>[console] Relative mouse motion (mouse look): <see cref="MouseDelta"/> grows by (dx, dy) and the pointer moves
    /// by as much (the DOM reads its movementX/Y from consecutive positions). <see cref="BdvEngine.Dev.VirtualInput.Look"/>.</summary>
    internal static void InjectLook(float dx, float dy)
    {
        _mouseDelta += new Vector2(dx, dy);
        _mouseX += dx;
        _mouseY += dy;
        _haveMouse = true;
        RawInput?.Invoke(new RawInputEvent { Kind = RawInputKind.MouseMove, X = _mouseX, Y = _mouseY, Dx = dx, Dy = dy });
    }

    /// <summary>[web-view] Let go of every held key and mouse button (as KeyUp / MouseUp events, so the DOM sees them too):
    /// a native child view (a web page) took the keyboard / mouse, and the releases will reach it instead of the game.</summary>
    internal static void ReleaseAll()
    {
        foreach (var k in _keysDown.ToArray())
            InjectRaw(new RawInputEvent { Kind = RawInputKind.KeyUp, Key = k });
        if (_leftDown)
            InjectRaw(new RawInputEvent { Kind = RawInputKind.MouseUp, Button = MouseButton.Left, X = _mouseX, Y = _mouseY });
        if (_rightDown)
            InjectRaw(new RawInputEvent { Kind = RawInputKind.MouseUp, Button = MouseButton.Right, X = _mouseX, Y = _mouseY });
        if (_middleDown)
            InjectRaw(new RawInputEvent { Kind = RawInputKind.MouseUp, Button = MouseButton.Middle, X = _mouseX, Y = _mouseY });
    }

    private static long _virtualUntilFrame = long.MinValue;
    private static bool _virtualHeld;
    /// <summary>[console] Injected input was used (and keys / buttons are still held): under the docked editor it reaches the
    /// game whatever has the focus, for this frame and the next.</summary>
    internal static void VirtualInputUntil(bool held)
    {
        _virtualHeld = held;
        _virtualUntilFrame = _frame + 2;
    }
    /// <summary>[console] The editor routes input to the game because of injected input (EditorViewport.ApplyRouting).</summary>
    internal static bool VirtualActive => _virtualHeld || _frame <= _virtualUntilFrame;

    /// <summary>[focus] The native window gained / lost the OS focus (Cmd+Tab, a click on another app): the DOM gets window
    /// <c>blur</c> / <c>focus</c>, queued with the input. GLFW reports the focus loss before it releases the keys still held, so
    /// a page sees <c>blur</c> first and can tell those synthetic key-ups (a lone Cmd/Super up after Cmd+Tab) from real ones.</summary>
    public static void AttachWindow(Silk.NET.Windowing.IView? view)
    {
        if (view == null)
            return;
        Action<bool> f = focused => Raw(new RawInputEvent { Kind = focused ? RawInputKind.Focus : RawInputKind.Blur });
        view.FocusChanged += f;
        lock (_unsubscribe)
            _unsubscribe.Add(() => view.FocusChanged -= f);
        if (view is Silk.NET.Windowing.IWindow window)
            AttachVisibility(window);
    }

    // [underhock] minimised / back: the page's visibilitychange, queued with the input
    private static void AttachVisibility(Silk.NET.Windowing.IWindow window)
    {
        bool wasMinimized = false;
        Action<Silk.NET.Windowing.WindowState> changed = state =>
        {
            bool isMinimized = state == Silk.NET.Windowing.WindowState.Minimized;
            if (isMinimized == wasMinimized)
                return;
            wasMinimized = isMinimized;
            Raw(new RawInputEvent { Kind = isMinimized ? RawInputKind.Hidden : RawInputKind.Shown });
        };
        window.StateChanged += changed;
        lock (_unsubscribe)
            _unsubscribe.Add(() => window.StateChanged -= changed);
    }

    public static void Shutdown()
    {
        Action[] offs;
        lock (_unsubscribe)
        {
            offs = _unsubscribe.ToArray();
            _unsubscribe.Clear();
        }
        foreach (var off in offs)
        {
            try
            {
                off();
            }
            catch { /* the device is gone already */ }
        }   // [malleus-sweep] #51
        _input = null;
        _keysDown.Clear();
    }
}

/// <summary>[dom] Kind of a raw input callback.</summary>
internal enum RawInputKind : byte
{
    KeyDown, KeyUp, Char, MouseMove, MouseDown, MouseUp, Wheel, Blur, Focus, Hidden, Shown
}

/// <summary>[dom] One raw input callback (window coordinates; wheel in Silk units, +Y = away from the user).</summary>
internal struct RawInputEvent
{
    public RawInputKind Kind;
    public Key Key;
    public bool Repeat;
    public int Char;
    public MouseButton Button;
    public float X, Y, Dx, Dy;
}

namespace BdvEngine.Gui;

/// <summary>
/// Stable z-tiers above sibling-order. Widgets placed in a higher layer render
/// on top of (and hit-test before) every widget in lower layers, regardless of
/// how either was added or whether anyone called BringToFront. Layer order is
/// back-to-front:
///   HUD      — the always-on screen UI (info panels, button bars, score readouts)
///   Panels   — slide-out drawers, side panels, anything secondary that opens
///              over the HUD but below modals (e.g., Sidebar)
///   Modals   — dialogs that demand attention (Help popup, city/entity panels,
///              confirmation prompts). Backdrops live here too.
///   Tooltips — transient hover hints that should never be obscured.
/// </summary>
public enum UiLayer
{
    HUD, Panels, Modals, Tooltips
}

/// <summary>
/// Top-level container. Owns the per-frame Context, performs hit testing, and
/// dispatches Update / Render down the tree. Game code constructs one Root, builds
/// the widget tree under it, then calls Root.Update / Root.Render each frame.
///
/// <para><b>Screen-space HUD (2D or 3D games):</b> <c>ui.Update(world, dt)</c> in update and
/// <c>ui.Render(world)</c> in the sketch's <c>hud:</c> hook / <c>Game.OnHud</c>. Coordinates are
/// window pixels whatever the camera does.</para>
/// <para><b>Camera-space (classic 2D path):</b> <c>Update(camera, vw, vh)</c> /
/// <c>Render(camera, vw, vh)</c> from <c>Render(shader)</c>, as before.</para>
/// <para><b>Scripted / tests:</b> <c>Update(in UiInput, dt, vw, vh)</c> drives everything from a
/// synthetic input snapshot.</para>
///
/// Root maintains four <see cref="UiLayer"/> containers as its direct children
/// in fixed back-to-front order. Calls to <see cref="Add{T}(T)"/> route to the
/// HUD layer by default; <see cref="Add{T}(T, UiLayer)"/> targets a specific
/// layer. Layer containers themselves are not pickable and don't clip, so they
/// add zero behavioral overhead vs. parenting directly to Root. On top of the
/// layers Root draws the tooltip and the drag ghost.
/// </summary>
public sealed class Root : Element
{
    public Font? Font;
    /// <summary>F9-toggled layout inspector. Owned here so every
    /// project gets it automatically.</summary>
    public readonly UiLayoutInspector LayoutInspector = new();
    public CanvasScaleMode ScaleMode = CanvasScaleMode.ConstantPixelSize;
    public float ReferenceWidth = 1600f;
    public float ReferenceHeight = 900f;
    /// <summary>0 = match width, 1 = match height, in-between blends. Only used by ScaleWithScreenSize.</summary>
    public float MatchWidthOrHeight = 0.5f;
    public float CurrentScale { get; private set; } = 1f;

    /// <summary>CSS rules for styled widgets under this root (see <see cref="UiStyleSheet"/>).</summary>
    public UiStyleSheet Styles = new();
    /// <summary>Drag &amp; drop controller.</summary>
    public readonly DragDrop Drag = new();
    /// <summary>Tooltip controller.</summary>
    public readonly TooltipManager Tooltips = new();
    /// <summary>Element with keyboard focus (Tab / arrows move it, Enter/Space click it).</summary>
    public Element? Focused
    {
        get; private set;
    }
    /// <summary>[wyrdmark-integ-ui] Browser parity: a focused element that left the tree (its panel closed) loses the focus at the next
    /// update, so it no longer holds the keyboard (a removed text field kept every game key away). Opt-in (default off: other games'
    /// UIs unchanged); gate tools/check_ui_focus.cs, docs/native/hud.md.</summary>
    public bool BlurDetachedFocus;
    /// <summary>True when focus was moved by the keyboard — styled boxes then draw a focus ring.</summary>
    public bool FocusVisible
    {
        get; private set;
    }
    /// <summary>When set, Tab/arrow navigation stays inside this subtree (modals set it).</summary>
    public Element? FocusScope;
    /// <summary>Monotonic update counter.</summary>
    public int Frame
    {
        get; private set;
    }

    /// <summary>When set true, the next mouse-down→up sequence is swallowed (no
    /// OnPointerDown / OnPointerClick / OnPointerUp dispatched to any element).
    /// Use when you spawn a UI element in response to a click that originated
    /// outside the UI — otherwise the new element receives the same click and
    /// e.g. immediately dismisses itself. Auto-clears after the release.</summary>
    public bool SuppressNextClick
    {
        get; set;
    }

    /// <summary>True while the pointer is over pickable UI or a drag is in flight — check it
    /// before handling world clicks. (<see cref="IsCursorOverUI"/> re-runs a hit test instead.)</summary>
    public bool WantsPointer => _ctx.Hovered != null || Drag.IsDragging;
    /// <summary>[malleus-hud] The pointer this frame, in UI (logical, post-scale) pixels — DOM <c>clientX/clientY</c> for code
    /// that follows a press across the screen (drags it runs itself).</summary>
    public System.Numerics.Vector2 Pointer => new(_ctx.MouseX, _ctx.MouseY);
    /// <summary>Same as <see cref="WantsPointer"/> for the most recently updated Root — what an
    /// engine can OR into <c>InputManager.UiWantsMouse</c> so camera controls yield. The engine
    /// clears it after reading each frame, so a Root that stops updating (a closed UI) can't keep
    /// the pointer captured.</summary>
    public static bool AnyWantsPointer
    {
        get; internal set;
    }

    /// <summary>True while this root's focused element takes typing (<see cref="Box.CapturesKeyboard"/>)
    /// or <see cref="KeyboardCaptured"/> is set — game hotkeys should stand down
    /// (<see cref="InputManager.UiWantsKeyboard"/> reports it engine-wide).</summary>
    public bool WantsKeyboard => KeyboardCaptured || (Focused is Box fb && fb.CapturesKeyboard && (!BlurDetachedFocus || fb.FindRoot() == this));   // [wyrdmark-integ-ui] (detached: not)
    /// <summary>Set while a custom UI field owns the keyboard (sticky; clear it on blur).</summary>
    public bool KeyboardCaptured
    {
        get; set;
    }
    /// <summary>Same as <see cref="WantsKeyboard"/> for any root updated this frame; the engine ORs it
    /// into <see cref="InputManager.UiWantsKeyboard"/> and clears it after reading.</summary>
    public static bool AnyWantsKeyboard
    {
        get; internal set;
    }

    /// <summary>Navigation keys the UI acted on this update (Escape handled, Tab / arrows moved focus,
    /// Enter / Space clicked). With live input they are also marked consumed in
    /// <see cref="InputManager.ConsumeKey"/>.</summary>
    public UiKeys ConsumedKeys
    {
        get; private set;
    }

    /// <summary>When set, this element is "under the pointer" every update instead of the hit-test
    /// result (it and its ancestors get <c>:hover</c>) — scripted screenshots, gamepad cursors, custom
    /// hit-testing. Null = normal hit-testing.</summary>
    public Element? HoverOverride
    {
        get; set;
    }

    /// <summary>The scroll box whose scrollbar thumb is being dragged, if any.</summary>
    public Box? ScrollbarDragging => _sbDrag;
    private Box? _sbDrag;
    private float _sbGrab;
    private bool _live;

    /// <summary>[framework] A game scene above this root's scene has the pointer (its UI is under it): this update sees
    /// the pointer away and the buttons up (Framework/SceneManager.Frame.cs). Off unless a scene sets it.</summary>
    internal bool PointerBlocked;

    /// <summary>[framework] A game scene above this root's scene takes the keyboard (a modal): this update sees no
    /// navigation keys and the root drops its focus, so a text field focused there stops typing.</summary>
    internal bool KeysBlocked;

    private bool _prevMouseDown, _prevRightDown;
    private bool _swallowingClick;
    private float _lastMouseX, _lastMouseY;
    private Element? _lastHovered;
    private Element? _pressTarget;
    private Element? _rightPressTarget;
    private readonly Context _ctx = new();
    private readonly Camera _screenCam = new() { Mode = ProjectionMode.Orthographic };
    private readonly List<Func<bool>> _escapeHandlers = new();
    private readonly List<Element> _focusables = new();

    /// <summary>One stretched container per <see cref="UiLayer"/>, indexed by enum value.
    /// Built once in the constructor and never removed — they're Root's only direct
    /// children. All public Add() routes elements into one of these.</summary>
    private readonly Panel[] _layers;
    private readonly Action<Context>?[] _layerRender = new Action<Context>?[4];

    public Root()
    {
        Pickable = false;
        X = 0;
        Y = 0;
        Width = 0;
        Height = 0;
        // Build layer containers in enum order so render walks them back-to-front.
        // Each is full-viewport stretched, non-pickable (so it doesn't intercept
        // clicks), and ClipChildren=false (so a layer can't trim a widget that
        // anchors past the viewport — e.g., the Sidebar's tab poking past 0).
        var names = System.Enum.GetValues(typeof(UiLayer));
        _layers = new Panel[names.Length];
        foreach (UiLayer l in names)
        {
            var p = new Panel(0, 0, 0, 0);
            p.AnchorTo(Anchor.StretchAll);
            p.NotPickable();
            p.NoClip();
            base.Add(p);
            _layers[(int)l] = p;
        }
        _ctx.Root = this;
    }

    /// <summary>Add a child to the specified UI layer. Layer order dominates
    /// sibling-order — anything in <see cref="UiLayer.Modals"/> renders above
    /// and hit-tests before anything in <see cref="UiLayer.Panels"/>, etc.</summary>
    public T Add<T>(T child, UiLayer layer) where T : Element
    {
        _layers[(int)layer].Add(child);
        return child;
    }

    /// <summary>Add a child to the default <see cref="UiLayer.HUD"/> layer.
    /// Hides the base <see cref="Element.Add{T}(T)"/> so existing call sites
    /// keep working unchanged — they just end up in HUD.</summary>
    public new T Add<T>(T child) where T : Element => Add(child, UiLayer.HUD);

    /// <summary>The container for a layer (to iterate or clear it).</summary>
    public Element Layer(UiLayer layer) => _layers[(int)layer];

    /// <summary>Remove a child regardless of which layer it lives in. Use this
    /// instead of <c>root.Children.Remove(x)</c> — that direct mutation now
    /// only sees the layer containers, not user-added widgets.</summary>
    public void Remove(Element child) => child.RemoveFromParent();

    /// <summary>Toggle every widget in a layer on/off in one call. Use
    /// from modal hosts to fully hide the underlying HUD when a modal
    /// opens — the engine's <see cref="SpriteLayer"/> tiers flatten
    /// across UI-tree depth, so text from "lower" layers can otherwise
    /// punch through an overlay panel's backdrop.</summary>
    public void SetLayerVisible(UiLayer layer, bool visible)
        => _layers[(int)layer].Visible = visible;

    /// <summary>Root's rect is the *logical* viewport (post-scale). Children anchor
    /// against this — so on ScaleWithScreenSize, anchors compute against the reference
    /// resolution and the whole tree visually scales when actual viewport differs.</summary>
    public override (float X, float Y, float W, float H) AbsoluteRect()
    {
        ComputeScale();
        return (0, 0, _ctx.ViewportW / CurrentScale, _ctx.ViewportH / CurrentScale);
    }

    /// <summary>True if the cursor is currently over any pickable Gui element. Use
    /// this from your game's input handlers to swallow clicks that landed on UI
    /// (otherwise a click on a button also passes through to whatever map/world
    /// hit-test you're running). Re-runs a fresh hit-test, so it reflects the
    /// current mouse position regardless of frame timing.</summary>
    public bool IsCursorOverUI
    {
        get
        {
            ComputeScale();
            var m = InputManager.GetMousePosition();
            return HitTest(this, m.X / CurrentScale, m.Y / CurrentScale) != null;
        }
    }

    private void ComputeScale()
    {
        CurrentScale = ScaleMode switch
        {
            CanvasScaleMode.ScaleWithScreenSize when ReferenceWidth > 0 && ReferenceHeight > 0
                => MathF.Pow(_ctx.ViewportW / ReferenceWidth, 1f - MatchWidthOrHeight)
                 * MathF.Pow(_ctx.ViewportH / ReferenceHeight, MatchWidthOrHeight),
            CanvasScaleMode.ConstantPhysicalSize when Gfx.WindowWidth > 0
                => Gfx.FramebufferWidth / (float)Gfx.WindowWidth,
            _ => 1f,
        };
        if (CurrentScale < 0.001f)
            CurrentScale = 1f;
    }

    public Root WithScaleMode(CanvasScaleMode mode)
    {
        ScaleMode = mode;
        return this;
    }
    public Root WithReferenceResolution(float w, float h)
    {
        ReferenceWidth = w;
        ReferenceHeight = h;
        return this;
    }

    /// <summary>Set the default font used by labels/buttons that don't override it.</summary>
    public Root WithFont(Font font)
    {
        Font = font;
        return this;
    }

    /// <summary>Add CSS rules (shorthand for <c>Styles.AddCss</c>).</summary>
    public Root Css(string css)
    {
        Styles.AddCss(css);
        return this;
    }

    // ── layout on demand ─────────────────────────────────────────────────────

    /// <summary>Resolve styles and lay the whole tree out NOW — no input, ticks or events — so rects,
    /// <see cref="Box.Computed"/> and absolute positions can be queried right after building (before the
    /// first <c>Update</c>). Uses the last viewport (or the window, or 1280×720).</summary>
    public void Layout()
    {
        int vw = _ctx.ViewportW > 0 ? _ctx.ViewportW : (Gfx.WindowWidth > 0 ? Gfx.WindowWidth : 1280);
        int vh = _ctx.ViewportH > 0 ? _ctx.ViewportH : (Gfx.WindowHeight > 0 ? Gfx.WindowHeight : 720);
        Layout(vw, vh);
    }

    /// <summary><see cref="Layout()"/> for an explicit viewport (window pixels).</summary>
    public void Layout(int viewportW, int viewportH)
    {
        _ctx.Root = this;
        _ctx.Styles = Styles;
        _ctx.ViewportW = viewportW;
        _ctx.ViewportH = viewportH;
        _ctx.DefaultFont = Font;
        _ctx.Camera ??= _screenCam;
        ComputeScale();
        _ctx.UIScale = CurrentScale;
        _ctx.LogicalW = viewportW / CurrentScale;
        _ctx.LogicalH = viewportH / CurrentScale;
        _ctx.LayoutPass++;
        for (int i = 0; i < _layers.Length; i++)
            Box.LayoutTree(_layers[i], _ctx);
    }

    // ── focus & escape ───────────────────────────────────────────────────────

    /// <summary>Give an element keyboard focus (null clears it).</summary>
    public void Focus(Element? e, bool visible = false)
    {
        Focused = e;
        FocusVisible = visible && e != null;
    }

    /// <summary>Register a handler for Escape; the most recently pushed runs first and returns
    /// true if it consumed the key. Modals use this. Remove with <see cref="PopEscape"/>.</summary>
    public void PushEscape(Func<bool> handler) => _escapeHandlers.Add(handler);
    public void PopEscape(Func<bool> handler) => _escapeHandlers.Remove(handler);

    // ── update entry points ──────────────────────────────────────────────────

    /// <summary>Classic camera-space update (2D games rendering the UI from Render(shader)).</summary>
    public void Update(Camera camera, int viewportW, int viewportH)
        => UpdateCore(UiInput.FromInputManager(), (float)Time.Delta, viewportW, viewportH, camera, camera, live: true);

    /// <summary>Screen-space HUD update with live input. Call from your update; pair with
    /// <see cref="Render(World)"/> in the hud pass. <paramref name="world"/>'s camera is used to
    /// anchor UI to world positions (floating numbers, markers).</summary>
    public void Update(World world, double dt)
    {
        int vw = Gfx.WindowWidth > 0 ? Gfx.WindowWidth : (_ctx.ViewportW > 0 ? _ctx.ViewportW : 1280);
        int vh = Gfx.WindowHeight > 0 ? Gfx.WindowHeight : (_ctx.ViewportH > 0 ? _ctx.ViewportH : 720);
        SyncScreenCamera(vw, vh);
        UpdateCore(UiInput.FromInputManager(), (float)dt, vw, vh, _screenCam, world.Camera, live: true);
    }

    /// <summary>Screen-space update from a synthetic input snapshot — tests, replays, scripted
    /// demos. Mouse coordinates are window pixels.</summary>
    public void Update(in UiInput input, float dt, int viewportW, int viewportH, Camera? worldCamera = null)
    {
        SyncScreenCamera(viewportW, viewportH);
        UpdateCore(input, dt, viewportW, viewportH, _screenCam, worldCamera, live: false);
    }

    private void SyncScreenCamera(int vw, int vh)
    {
        // Ortho camera whose ScreenToWorld is the identity, so classic widgets (which convert
        // screen → world through ctx.Camera) land on screen pixels in the HUD pass.
        _screenCam.Mode = ProjectionMode.Orthographic;
        _screenCam.X = vw / 2f;
        _screenCam.Y = vh / 2f;
        _screenCam.Zoom = 1f;
    }

    private void BlockInputForScene(ref UiInput inp)
    {
        if (PointerBlocked)
        {
            inp.MouseX = -1e6f;
            inp.MouseY = -1e6f;
            inp.Left = false;
            inp.Right = false;
            inp.Middle = false;
            inp.Wheel = 0;
        }
        if (KeysBlocked)
        {
            inp.Pressed = UiKeys.None;
            if (Focused != null)
                Focus(null);
        }
    }

    private void UpdateCore(UiInput inp, float dt, int viewportW, int viewportH, Camera camera, Camera? worldCamera, bool live)
    {
        BlockInputForScene(ref inp);
        Frame++;
        _ctx.Frame = Frame;
        _ctx.LayoutPass++;
        _ctx.Dt = dt;
        _ctx.Time += dt;
        _ctx.Root = this;
        _ctx.Styles = Styles;
        _ctx.Camera = camera;
        _ctx.WorldCamera = worldCamera;
        _ctx.ViewportW = viewportW;
        _ctx.ViewportH = viewportH;
        _ctx.DefaultFont = Font;
        ComputeScale();
        if (BlurDetachedFocus && Focused != null && Focused.FindRoot() != this)
            Focus(null);   // [wyrdmark-integ-ui]
        _ctx.UIScale = CurrentScale;
        _ctx.LogicalW = viewportW / CurrentScale;
        _ctx.LogicalH = viewportH / CurrentScale;
        bool down = inp.Left;
        // Convert mouse from actual screen pixels into logical (post-scale) coords.
        _ctx.MouseX = inp.MouseX / CurrentScale;
        _ctx.MouseY = inp.MouseY / CurrentScale;
        _ctx.MouseDown = down;
        _ctx.MouseClicked = down && !_prevMouseDown;
        _ctx.MouseReleased = !down && _prevMouseDown;
        _ctx.RightDown = inp.Right;
        _ctx.RightClicked = inp.Right && !_prevRightDown;
        _ctx.RightReleased = !inp.Right && _prevRightDown;
        _ctx.Shift = inp.Shift;
        _ctx.Ctrl = inp.Ctrl;
        _ctx.Alt = inp.Alt;
        _ctx.KeysPressed = inp.Pressed;
        _ctx.Wheel = 0;
        _live = live;
        ConsumedKeys = UiKeys.None;
        Drag.EndedThisFrame = false;

        Styles.SetViewport(_ctx.LogicalW, _ctx.LogicalH);   // [malleus-hud] vw / vh / @media follow the window
        Styles.Poll(dt);
        Tweens.UpdateFromRoot(dt);

        _ctx.Hovered = HoverOverride ?? HitTest(this, _ctx.MouseX, _ctx.MouseY);
        // Capturing element (e.g., slider being dragged) overrides hover.
        if (_ctx.Capturing != null)
            _ctx.Hovered = _ctx.Capturing;
        if (_sbDrag != null)
            _ctx.Hovered = _sbDrag;
        for (var e = _ctx.Hovered; e != null; e = e.Parent)
            e.HoverStamp = Frame;

        // scrollbars: hovering the bar lights the thumb; pressing grabs it (or pages), and the press
        // never reaches the content underneath
        bool sbPress = false;
        if (_sbDrag != null)
        {
            if (_ctx.MouseDown)
            {
                var (rx, ry, rw, rh) = _sbDrag.AbsoluteRect();
                if (_sbDrag.ScrollbarGeometry(new UiRect(rx, ry, rw, rh), out var track, out var thumb, out _))
                    _sbDrag.DragThumbTo(_ctx.MouseY - _sbGrab, track, thumb.H);
                _sbDrag.ThumbHotFrame = Frame;
            }
            if (!_ctx.MouseDown)
            {
                _sbDrag.ThumbDragging = false;
                _sbDrag = null;
                sbPress = _ctx.MouseReleased;
            }
            else
                sbPress = true;
        }
        else if (!Drag.IsDragging && _pressTarget == null)
            for (var e = _ctx.Hovered; e != null; e = e.Parent)
                if (e is Box sb && sb.Computed.Overflow == Overflow.Scroll && sb.ScrollbarHit(_ctx, _ctx.MouseX, _ctx.MouseY, out bool onThumb, out var thumb, out _))
                {
                    if (onThumb)
                        sb.ThumbHotFrame = Frame;
                    if (_ctx.MouseClicked)
                    {
                        if (onThumb)
                        {
                            _sbDrag = sb;
                            sb.ThumbDragging = true;
                            _sbGrab = _ctx.MouseY - thumb.Y;
                        }
                        else
                            sb.ScrollPage(_ctx.MouseY < thumb.Y ? -1 : 1);
                        sbPress = true;
                    }
                    break;
                }

        // ── Pointer event dispatch ─────────────────────────────────────────────
        var pe = new PointerEvent(
            _ctx.MouseX, _ctx.MouseY,
            _ctx.MouseX - _lastMouseX, _ctx.MouseY - _lastMouseY,
            _ctx.MouseDown, _ctx.RightDown, PointerButton.Left, _ctx.Shift, _ctx.Ctrl, _ctx.Alt);

        var current = _ctx.Hovered;
        if (current != _lastHovered)
        {
            _lastHovered?.DispatchPointerExit(pe);
            current?.DispatchPointerEnter(pe);
            _lastHovered = current;
        }

        // SuppressNextClick: arm the swallow on this frame's MouseClicked, then
        // skip down/up/click dispatches until the release ends the sequence.
        if (SuppressNextClick && _ctx.MouseClicked)
        {
            _swallowingClick = true;
            SuppressNextClick = false;
        }

        if (sbPress && _ctx.MouseClicked)
            _swallowingClick = true;   // the scrollbar took this press
        if (_ctx.MouseClicked && !_swallowingClick)
        {
            if (current != null)
            {
                current.DispatchPointerDown(pe);
                for (var e = current; e != null; e = e.Parent)
                if (e is Box pb && pb.PointerDown != null && pb.PointerDown(pe))
                    break;   // [malleus-hud]
                _pressTarget = current;
                Drag.Press(current, _ctx.MouseX, _ctx.MouseY, _ctx);
            }
            // click-to-focus (or blur when clicking empty space / an unfocusable element)
            Element? f = null;
            for (var e = current; e != null; e = e.Parent)
            if (e is Box b && b.Focusable)
            {
                f = e;
                break;
            }
            Focus(f);
        }
        if (_pressTarget != null && _ctx.MouseDown)
            for (var e = _pressTarget; e != null; e = e.Parent)
                e.PressStamp = Frame;
        if (_pressTarget != null && _ctx.MouseDown && (pe.DeltaX != 0 || pe.DeltaY != 0) && !Drag.IsDragging)
            _pressTarget.DispatchPointerDrag(pe);

        // drag & drop (may start, hover, drop or cancel)
        Drag.Update(this, _ctx);

        if (_ctx.MouseReleased)
        {
            if (_swallowingClick)
            {
                _swallowingClick = false;
            }
            else if (_pressTarget != null)
            {
                _pressTarget.DispatchPointerUp(pe);
                if (_pressTarget == current && !Drag.EndedThisFrame)
                {
                    _pressTarget.DispatchPointerClick(pe);
                    // Styled widgets bubble the click to the nearest handler (DOM semantics).
                    if (current.IsNativeUi)
                        Bubble(current, pe, right: false);
                }
            }
            _pressTarget = null;
        }

        // right button: cancels a drag, otherwise a right-click bubbles to styled handlers
        if (_ctx.RightClicked && !Drag.IsDragging && !Drag.EndedThisFrame)
            _rightPressTarget = current;
        if (_ctx.RightClicked && !_swallowingClick)   // [malleus-hud] pointerdown of the right button bubbles too
            for (var e = current; e != null; e = e.Parent)
            if (e is Box pb && pb.PointerDown != null && pb.PointerDown(pe.WithButton(PointerButton.Right)))
                break;
        if (_ctx.RightReleased)
        {
            if (_rightPressTarget != null && _rightPressTarget == current && !Drag.IsDragging && current.IsNativeUi)
                Bubble(current, pe.WithButton(PointerButton.Right), right: true);
            _rightPressTarget = null;
        }

        // wheel → nearest scrollable styled box under the cursor
        // [malleus-hud] wheel handlers (Box.Wheel) bubble first and may take it (DOM wheel + preventDefault)
        Box? scroller = null;
        bool wheelRead = false, wheelTaken = false;
        float wheelD = 0;
        for (var e = current; e != null; e = e.Parent)
        {
            if (e is not Box b)
                continue;
            if (b.Wheel != null && !wheelTaken)
            {
                if (!wheelRead)
                {
                    wheelD = live ? InputManager.ConsumeWheelDelta() : inp.Wheel;
                    wheelRead = true;
                }
                if (wheelD != 0 && b.Wheel(wheelD))
                    wheelTaken = true;
            }
            if (scroller == null && b.CanScroll)
                scroller = b;
        }
        if (scroller != null && !wheelTaken)
        {
            float wheel = wheelRead ? wheelD : live ? InputManager.ConsumeWheelDelta() : inp.Wheel;
            if (wheel != 0)
                scroller.ScrollBy(-wheel * 48f);
        }

        HandleKeys();

        Tooltips.Update(_ctx, suppressed: Drag.IsDragging || _ctx.MouseDown);

        Update(_ctx);

        if (_ctx.MouseReleased)
            _ctx.Capturing = null;
        _lastMouseX = _ctx.MouseX;
        _lastMouseY = _ctx.MouseY;
        _prevMouseDown = down;
        _prevRightDown = inp.Right;
        AnyWantsPointer = WantsPointer || _sbDrag != null;
        if (WantsKeyboard)
        {
            AnyWantsKeyboard = true;
            if (live)
                InputManager.ClaimKeyboard();
        }

        if (live)
            LayoutInspector.Update(this, _ctx);
    }

    private static void Bubble(Element target, PointerEvent pe, bool right)
    {
        for (var e = target; e != null; e = e.Parent)
        {
            if (e is not Box b)
                continue;
            if (right ? b.HandleRightClick(pe) : b.HandleClick(pe))
                return;
        }
    }

    private void HandleKeys()
    {
        var k = _ctx.KeysPressed;
        if (k == UiKeys.None)
            return;
        if ((k & UiKeys.Escape) != 0 && !Drag.IsDragging && !Drag.EndedThisFrame)
        {
            bool consumed = false;
            for (int i = _escapeHandlers.Count - 1; i >= 0 && !consumed; i--)
                consumed = _escapeHandlers[i]();
            if (!consumed && Focused != null)
            {
                Focus(null);
                consumed = true;
            }
            if (consumed)
                Consume(UiKeys.Escape, Key.Escape);
        }
        if ((k & UiKeys.Tab) != 0)
        {
            var before = Focused;
            MoveFocus(_ctx.Shift ? -1 : 1);
            if (Focused != before)
                Consume(UiKeys.Tab, Key.Tab);
        }
        if (Focused != null)
        {
            if ((k & (UiKeys.Enter | UiKeys.Space)) != 0 && Focused is Box fb && fb.HandleClick(new PointerEvent(_ctx.MouseX, _ctx.MouseY, 0, 0, false)))
            {
                if ((k & UiKeys.Enter) != 0)
                {
                    Consume(UiKeys.Enter, Key.Enter);
                    Consume(UiKeys.None, Key.KeypadEnter);
                }
                if ((k & UiKeys.Space) != 0)
                    Consume(UiKeys.Space, Key.Space);
            }
            var f0 = Focused;
            if ((k & UiKeys.Up) != 0)
            {
                MoveFocusSpatial(0, -1);
                Consume(UiKeys.Up, Key.Up);
            }
            if ((k & UiKeys.Down) != 0)
            {
                MoveFocusSpatial(0, 1);
                Consume(UiKeys.Down, Key.Down);
            }
            if ((k & UiKeys.Left) != 0)
            {
                MoveFocusSpatial(-1, 0);
                Consume(UiKeys.Left, Key.Left);
            }
            if ((k & UiKeys.Right) != 0)
            {
                MoveFocusSpatial(1, 0);
                Consume(UiKeys.Right, Key.Right);
            }
        }
    }

    private void Consume(UiKeys uk, Key key)
    {
        ConsumedKeys |= uk;
        if (_live)
            InputManager.ConsumeKey(key);
    }

    private void CollectFocusables(Element e)
    {
        if (!Box.IsDisplayed(e) || !e.Interactable)
            return;
        if (e is Box b && b.Focusable && b.Enabled)
            _focusables.Add(e);
        for (int i = 0; i < e.Children.Count; i++)
            CollectFocusables(e.Children[i]);
    }

    /// <summary>Tab order: tree order inside <see cref="FocusScope"/> (or the whole root).</summary>
    public void MoveFocus(int dir)
    {
        _focusables.Clear();
        CollectFocusables(FocusScope ?? this);
        if (_focusables.Count == 0)
            return;
        int i = Focused != null ? _focusables.IndexOf(Focused) : -1;
        i = i < 0 ? (dir > 0 ? 0 : _focusables.Count - 1) : (i + dir + _focusables.Count) % _focusables.Count;
        Focus(_focusables[i], visible: true);
    }

    /// <summary>Move focus to the nearest focusable in a direction (gamepad-style).</summary>
    public void MoveFocusSpatial(float dx, float dy)
    {
        if (Focused == null)
        {
            MoveFocus(1);
            return;
        }
        _focusables.Clear();
        CollectFocusables(FocusScope ?? this);
        var (fx, fy, fw, fh) = Focused.AbsoluteRect();
        float cx = fx + fw * 0.5f, cy = fy + fh * 0.5f;
        Element? best = null;
        float bestScore = float.MaxValue;
        foreach (var e in _focusables)
        {
            if (e == Focused)
                continue;
            var (ex, ey, ew, eh) = e.AbsoluteRect();
            float ox = ex + ew * 0.5f - cx, oy = ey + eh * 0.5f - cy;
            float along = ox * dx + oy * dy;
            if (along <= 1f)
                continue;
            float across = MathF.Abs(ox * dy - oy * dx);
            float score = along + across * 2f;
            if (score < bestScore)
            {
                bestScore = score;
                best = e;
            }
        }
        if (best != null)
            Focus(best, visible: true);
    }

    // ── render ───────────────────────────────────────────────────────────────

    public void Render(Camera camera, int viewportW, int viewportH)
    {
        _ctx.Camera = camera;
        _ctx.ViewportW = viewportW;
        _ctx.ViewportH = viewportH;
        _ctx.DefaultFont = Font;
        ComputeScale();
        _ctx.UIScale = CurrentScale;
        Render(_ctx);
    }

    /// <summary>Screen-space HUD render (the sketch <c>hud:</c> hook / <c>Game.OnHud</c>).</summary>
    public void Render(World world)
    {
        int vw = Gfx.WindowWidth > 0 ? Gfx.WindowWidth : _ctx.ViewportW;
        int vh = Gfx.WindowHeight > 0 ? Gfx.WindowHeight : _ctx.ViewportH;
        Render(vw, vh, world.Camera);
    }

    /// <summary>Screen-space render with an explicit viewport (also works headless).</summary>
    public void Render(int viewportW, int viewportH, Camera? worldCamera = null)
    {
        SyncScreenCamera(viewportW, viewportH);
        _ctx.Camera = _screenCam;
        if (worldCamera != null)
            _ctx.WorldCamera = worldCamera;
        _ctx.ViewportW = viewportW;
        _ctx.ViewportH = viewportH;
        _ctx.DefaultFont = Font;
        ComputeScale();
        _ctx.UIScale = CurrentScale;
        Render(_ctx);
    }

    /// <summary>Override the base tree walk so each UiLayer flushes its
    /// SpriteBatcher queues (UIBack + UI + Overlay) before the next
    /// layer starts drawing. Without this flush, higher-UiLayer BG
    /// quads would still get overdrawn by lower-UiLayer TEXT — because
    /// SpriteLayer.UI flushes globally AFTER UIBack, regardless of
    /// which UiLayer container the widget lives in. The flush turns
    /// each UiLayer into its own painter's-algorithm pass so a Panels
    /// widget always fully occludes any HUD content beneath it.
    /// Styled widgets (UiDraw) are flushed at the same boundaries, and
    /// the tooltip + drag ghost draw last, above everything.</summary>
    public override void Render(Context ctx)
    {
        if (!Visible)
            return;
        bool gl = Gfx.Ctx != null;
        float dpr = (Gfx.WindowWidth > 0 ? Gfx.FramebufferWidth / (float)Gfx.WindowWidth : 1f) * CurrentScale;
        _ctx.LogicalW = ctx.ViewportW / CurrentScale;
        _ctx.LogicalH = ctx.ViewportH / CurrentScale;
        UiDraw.SetViewport(_ctx.LogicalW, _ctx.LogicalH, dpr);
        if (_ctx.LogicalW > 0 && _ctx.LogicalH > 0)
        {
            CssParser.ViewportW = _ctx.LogicalW;
            CssParser.ViewportH = _ctx.LogicalH;
        }   // [malleus-church] vh / vw
        UiDraw.ResetStacks();
        UiCompositor.NewFrame();   // [malleus-hud]
        UiDraw.MarkLegacyPending();
        ZOrder.RenderPass++;
        for (int i = 0; i < Behaviors.Count; i++)
            Behaviors[i].Render(ctx, this);
        // Walk each layer container in enum order, flushing between. A layer is a stacking context
        // for z-indexed boxes inside it.
        for (int i = 0; i < _layers.Length; i++)
        {
            if (ZOrder.HasZ(_layers[i]))
                ZOrder.RenderScope(_layers[i], ctx, _layerRender[i] ??= _layers[i].Render);
            else
                _layers[i].Render(ctx);
            if (gl)
                SpriteBatcher.Flush();
            UiDraw.Flush();
        }
        Tooltips.Render(ctx);
        Drag.Render(ctx);
        if (gl)
            SpriteBatcher.Flush();
        UiDraw.Flush();
        if (gl)
        {
            LayoutInspector.Render(this, ctx);
            SpriteBatcher.Flush();
        }
    }

    /// <summary>Depth-first reverse-order pick — last drawn is topmost.
    /// Skips non-Interactable subtrees so disabled panels stop receiving input.</summary>
    private static Element? HitTest(Element el, float sx, float sy)
    {
        if (!el.Visible || !el.Interactable)
            return null;
        if (el.ClipsHitTest && !el.ContainsScreenPoint(sx, sy))
            return null;
        ZOrder.HitPass++;
        // each layer is its own stacking context (z-index never lifts a box above a higher layer)
        for (int i = el.Children.Count - 1; i >= 0; i--)
        {
            var hit = ZOrder.Hit(el.Children[i], sx, sy, inScope: false);
            if (hit != null)
                return hit;
        }
        return el.Pickable && el.ContainsScreenPoint(sx, sy) ? el : null;
    }

    /// <summary>Topmost pickable element at a logical point (public hit test).</summary>
    public Element? ElementAt(float x, float y) => HitTest(this, x, y);

    /// <summary>The context of the last update (read-only use: tests, custom widgets).</summary>
    public Context Context => _ctx;
}

using System.Collections.Concurrent;
using Silk.NET.Input;
using BdvEngine.Dom.Css;
using BdvEngine.Dom.Layout;
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

using Geometry = BdvEngine.Dom.Layout.Geometry;

/// <summary>
/// Turns the engine's raw input (in arrival order) into browser events: pointer / mouse (over, out, enter, leave, move,
/// down, up, click, dblclick, contextmenu, auxclick), wheel (+ scrolling), keyboard (keydown / keyup with key, code,
/// keyCode), text editing in inputs / textareas, focus / blur with :focus / :focus-visible / :focus-within, :hover /
/// :active, pointer capture, HTML5 drag and drop with DataTransfer, range / checkbox / radio / select behaviour.
/// </summary>
internal sealed class InputDispatcher
{
    private readonly ConcurrentQueue<RawInputEvent> _queue = new();
    private bool _subscribed;

    /// <summary>Pointer position (CSS px, viewport); -1 when outside / unknown.</summary>
    public float X = -1, Y = -1;
    private float _lastMoveX, _lastMoveY;
    private int _buttons;
    private bool _shift, _ctrl, _alt, _meta;

    private Element? _hover;
    private readonly List<Element> _hoverChain = new();
    private readonly List<Element> _activeChain = new();
    private Element? _capture;
    private readonly Element?[] _downTarget = new Element?[3];
    private bool _compatSuppressed;
    private bool _downOnUi;
    private double _lastClickTime;
    private float _lastClickX, _lastClickY;
    private int _clickCount;

    // drag and drop
    private Element? _dragArmed;
    private float _dragStartX, _dragStartY;
    private bool _dragging;
    private ScrollbarPress? _scrollbar;   // the button is down on a scroll bar
    private bool _pointerOut;   // a drag cancelled the pointer stream: the next hover update re-enters (pointer events only)
    private DataTransfer? _dt;
    private Element? _dragOver;
    private bool _dropAllowed;
    private string _dropEffect = "none";
    private double _lastDragOver;
    internal Element? DragImageElement;
    internal float DragImageX, DragImageY;   // pointer offset inside the drag image (CSS px)

    // controls
    private HTMLInputElement? _rangeDrag;
    private Element? _textDrag;
    private bool _suppressChars;
    private string? _focusValue;
    private SelectPopup? _popup;
    private bool _hoverDirty;
    internal readonly TitleTip Tip = new();   // the title="…" tooltip (DOM.titleTooltips)

    public Element? CaptureTarget => _capture;
    public bool WantsPointer
    {
        get; private set;
    }
    public bool WantsKeyboard
    {
        get; private set;
    }
    /// <summary>[lx-term] Elements that, focused, take the keyboard like a text field (DOM.wantsKeyboard, game hotkeys stand down)
    /// without being editable — terminal views.</summary>
    internal static readonly HashSet<Element> KeyboardSinks = new();

    /// <summary>Pixels scrolled per wheel unit (a mouse-wheel notch).</summary>
    public static float WheelPixels = 100;

    private void EnsureSubscribed()
    {
        if (_subscribed)
            return;
        _subscribed = true;
        InputManager.RawInput += e => _queue.Enqueue(e);
    }

    /// <summary>Feed an event directly (tests / gates): window coordinates.</summary>
    internal void Inject(RawInputEvent e)
    {
        EnsureSubscribed();
        InputManager.InjectRaw(e);
    }

    // ── per tick ─────────────────────────────────────────────────────────────────

    public void Process(Document doc)
    {
        EnsureSubscribed();
        doc.SyncPointerLock();
        if (doc._pointerLock == null)
            _lockX = float.NaN;
        while (_queue.TryDequeue(out var e))
            Handle(doc, e);
        if (_hoverDirty || DOM.Frame % 2 == 0)
        {
            _hoverDirty = false;
            if (!_dragging && X >= 0 && !InputManager.CursorLocked)
                UpdateHover(doc, Hit(doc), fire: true);
        }
        if (_dragging && _dragOver != null && DOM.Now - _lastDragOver > 50)
            DragOverTick(doc);
        _scrollbar?.Update();
        Tip.Update(doc, _dragging || _capture != null || _popup != null || InputManager.CursorLocked ? null : _hover, X, Y, _buttons);
        var focus = doc._active;
        WantsKeyboard = focus != null && focus._connected && (IsTextField(focus) || (KeyboardSinks.Count > 0 && KeyboardSinks.Contains(focus)));   // [lx-term] terminal views
        WantsPointer = _dragging || _capture != null || _rangeDrag != null || (_downOnUi && _buttons != 0)
            || (_hover != null && !IsPageSurface(_hover));
        if (focus is HTMLInputElement fi && fi.IsTextLike)
            KeepCaretVisible(fi);
    }

    /// <summary>The page itself rather than UI: the root, the body, or a WebGL renderer's window canvas (the 3D view the game
    /// reads input from) — the pointer over them doesn't make <see cref="WantsPointer"/> true.</summary>
    private static bool IsPageSurface(Element e) => e is HTMLHtmlElement or HTMLBodyElement or HTMLCanvasElement { isWebGLSurface: true };

    /// <summary>Report UI ownership of pointer / keyboard to the engine (camera controllers, gameplay hotkeys).</summary>
    public void Publish()
    {
        if (WantsPointer)
            BdvEngine.Gui.Root.AnyWantsPointer = true;
        if (WantsKeyboard)
        {
            BdvEngine.Gui.Root.AnyWantsKeyboard = true;
            InputManager.ClaimKeyboard();
        }
        UpdateCursor();
    }

    internal void OnScrolled(Element e) => _hoverDirty = true;

    /// <summary>A subtree is leaving the document: drop hover / active / capture / drag / focus references into it (the
    /// focus moves to nothing without events, like the browser's focus fixup).</summary>
    internal void NodeRemoving(Node n)
    {
        bool Inside(Element? e) => e != null && (ReferenceEquals(e, n) || n.contains(e));
        if (Inside(_hover))
        {
            _hover = null;
            _hoverDirty = true;
        }
        for (int i = _hoverChain.Count - 1; i >= 0; i--)
        if (Inside(_hoverChain[i]))
        {
            SetState(_hoverChain[i], UiState.Hover, false);
            _hoverChain.RemoveAt(i);
        }
        for (int i = _activeChain.Count - 1; i >= 0; i--)
        if (Inside(_activeChain[i]))
        {
            SetState(_activeChain[i], UiState.Active, false);
            _activeChain.RemoveAt(i);
        }
        if (Inside(_capture))
            _capture = null;
        if (Inside(_rangeDrag))
            _rangeDrag = null;
        if (Inside(_textDrag))
            _textDrag = null;
        if (Inside(_dragArmed))
            _dragArmed = null;
        if (Inside(_scrollbar?.Element))
            _scrollbar = null;
        if (Inside(DragImageElement) && _dragSource != null && !Inside(_dragSource))
            DragImageElement = _dragSource;
        if (Inside(_dragOver))
            _dragOver = null;
        var doc = n.OwnerDocOrSelf();
        if (Inside(doc._active))
        {
            var f = doc._active!;
            SetState(f, UiState.Focus, false);
            SetState(f, UiState.FocusVisible, false);
            for (Node? p = f; p is Element a; p = p._parent)
                SetState(a, UiState.FocusWithin, false);
            doc._active = null;
            _focusValue = null;
        }
        if (_popup != null && Inside(_popup.Select))
        {
            var pp = _popup;
            _popup = null;
            pp.Close();
        }
    }

    private Element? Hit(Document doc)
    {
        if (X < 0 || Y < 0)
            return null;
        if (_popup != null && !_popup.Root._connected)
            _popup = null;
        return Paint.HitTester.ElementFromPoint(doc, X, Y);
    }

    private void Handle(Document doc, RawInputEvent e)
    {
        if (e.Kind is RawInputKind.Blur or RawInputKind.Focus)   // [focus] the OS window's focus (InputManager.AttachWindow)
        {
            try
            {
                DOM.window.dispatchEvent(new FocusEvent(e.Kind == RawInputKind.Blur ? "blur" : "focus") { isTrusted = true });
            }
            catch (Exception ex) { Console.Error.WriteLine("[dom] window " + e.Kind + ": " + ex.Message); }
            return;
        }
        if (e.Kind is RawInputKind.Hidden or RawInputKind.Shown)
        {
            doc.SetHidden(e.Kind == RawInputKind.Hidden);
            return;
        }
        bool mouse = e.Kind is RawInputKind.MouseMove or RawInputKind.MouseDown or RawInputKind.MouseUp or RawInputKind.Wheel;
        if (mouse)
        {
            if (InputManager.CursorLocked)
            {
                // DOM pointer lock: every mouse event goes to the lock element with movement deltas
                if (doc.pointerLockElement is { } pl)
                    Locked(doc, pl, e);
                return;
            }
            if (InputManager.Routed)
            {
                if (!InputManager.RouteMouse && e.Kind != RawInputKind.MouseUp)
                {
                    if (X >= 0)
                        Leave(doc);
                    return;
                }
                e.X -= InputManager.RouteOrigin.X;
                e.Y -= InputManager.RouteOrigin.Y;
            }
            X = e.X;
            Y = e.Y;
            if (X < 0 || Y < 0 || X >= DOM.ViewportWidth || Y >= DOM.ViewportHeight)
            {
                if (e.Kind == RawInputKind.MouseMove && _buttons == 0 && _capture == null && !_dragging)
                {
                    Leave(doc);
                    return;
                }
            }
        }
        else if (InputManager.Routed && !InputManager.RouteKeyboard)
            return;
        if (_clickLog && mouse)
            Console.Error.WriteLine($"[dom] raw {e.Kind} at {X},{Y} hit={Desc(Hit(doc))} capture={Desc(_capture)}");
        if (e.Kind is RawInputKind.MouseDown or RawInputKind.Wheel or RawInputKind.KeyDown)
            Tip.Suppress();   // a press, wheel or key closes the title tooltip
        switch (e.Kind)
        {
            case RawInputKind.MouseMove:
                MouseMove(doc);
                break;
            case RawInputKind.MouseDown:
                MouseDown(doc, ButtonIndex(e.Button));
                break;
            case RawInputKind.MouseUp:
                MouseUp(doc, ButtonIndex(e.Button));
                break;
            case RawInputKind.Wheel:
                Wheel(doc, e.Dx, e.Dy);
                break;
            case RawInputKind.KeyDown:
                KeyDown(doc, e.Key, e.Repeat);
                break;
            case RawInputKind.KeyUp:
                KeyUp(doc, e.Key);
                break;
            case RawInputKind.Char:
                Char(doc, e.Char);
                break;
        }
    }

    private float _lockX = float.NaN, _lockY;

    /// <summary>Mouse input under pointer lock: pointer / mouse events at the lock element; clientX/Y frozen where the lock
    /// started, movementX/Y the raw cursor motion.</summary>
    private void Locked(Document doc, Element target, RawInputEvent e)
    {
        float mx = 0, my = 0;
        if (e.Kind == RawInputKind.MouseMove)
        {
            if (float.IsNaN(_lockX) && X >= 0)
            {
                _lockX = X;
                _lockY = Y;
            }   // motion counts from where the lock started
            if (!float.IsNaN(_lockX))
            {
                mx = e.X - _lockX;
                my = e.Y - _lockY;
            }
            _lockX = e.X;
            _lockY = e.Y;
            if (mx == 0 && my == 0)
                return;
        }
        T Ev<T>(T ev, int button) where T : MouseEvent
        {
            Mouse(ev, target, button);
            ev.movementX = mx;
            ev.movementY = my;
            return ev;
        }
        switch (e.Kind)
        {
            case RawInputKind.MouseMove:
                Fire(target, Ev(new PointerEvent("pointermove"), -1));
                Fire(target, Ev(new MouseEvent("mousemove"), 0));
                break;
            case RawInputKind.MouseDown:
                {
                    int bi = ButtonIndex(e.Button);
                    if (bi < 0)
                        return;
                    bool first = _buttons == 0;
                    _buttons |= ButtonBit(bi);
                    if (first)
                        Fire(target, Ev(new PointerEvent("pointerdown"), bi));
                    Fire(target, Ev(new MouseEvent("mousedown"), bi));
                    break;
                }
            case RawInputKind.MouseUp:
                {
                    int bi = ButtonIndex(e.Button);
                    if (bi < 0)
                        return;
                    _buttons &= ~ButtonBit(bi);
                    Fire(target, Ev(new MouseEvent("mouseup"), bi));
                    if (_buttons == 0)
                        Fire(target, Ev(new PointerEvent("pointerup"), bi));
                    // (a PointerEvent, like Chrome's click / auxclick: listeners typed by lib.dom's PointerEvent receive it)
                    Fire(target, Ev(new PointerEvent(bi == 0 ? "click" : "auxclick"), bi));
                    break;
                }
            case RawInputKind.Wheel:
                {
                    var ev = Ev(new WheelEvent("wheel"), 0);
                    ev.deltaX = -e.Dx * WheelPixels;
                    ev.deltaY = -e.Dy * WheelPixels;
                    Fire(target, ev);
                    break;
                }
        }
    }

    private static int ButtonIndex(MouseButton b) => b switch { MouseButton.Left => 0, MouseButton.Middle => 1, MouseButton.Right => 2, _ => -1 };
    private static int ButtonBit(int i) => i switch { 0 => 1, 1 => 4, 2 => 2, _ => 0 };

    private void Leave(Document doc)
    {
        X = Y = -1;
        UpdateHover(doc, null, fire: true);
    }

    // ── event construction ───────────────────────────────────────────────────────

    private T Mouse<T>(T ev, Element? target, int button, int detail = 0, EventTarget? related = null, bool bubbles = true, bool cancelable = true) where T : MouseEvent
    {
        ev.bubbles = bubbles;
        ev.cancelable = cancelable;
        ev.composed = true;
        ev.isTrusted = true;
        ev.clientX = ev.screenX = ev.pageX = X;
        ev.clientY = ev.screenY = ev.pageY = Y;
        ev.movementX = X - _lastMoveX;
        ev.movementY = Y - _lastMoveY;
        ev.button = button;
        ev.buttons = _buttons;
        ev.detail = detail;
        ev.relatedTarget = related;
        ev.shiftKey = _shift;
        ev.ctrlKey = _ctrl;
        ev.altKey = _alt;
        ev.metaKey = _meta;
        if (target != null && target._box != null)
        {
            var (lx, ly) = ToLocal(target, X, Y);
            ev.offsetX = lx - target._box.BorderL;
            ev.offsetY = ly - target._box.BorderT;
        }
        if (ev is PointerEvent pe)
        {
            pe.pressure = _buttons != 0 ? 0.5 : 0;
        }
        return ev;
    }

    private static (float x, float y) ToLocal(Element e, float x, float y)
    {
        var b = e._box;
        if (b == null)
            return (x, y);
        var m = Geometry.ToViewport(b).Invert();
        return m.Map(x, y);
    }

    private static bool Fire(Element? target, DomEvent ev) => target == null || target.dispatchEvent(ev);

    private static bool IsDisabledControl(Element? e)
    {
        for (var n = e; n != null; n = n._parent as Element)
            if (n is HTMLElement h && h.IsDisabled)
                return true;
        return false;
    }

    // ── hover ────────────────────────────────────────────────────────────────────

    private void UpdateHover(Document doc, Element? target, bool fire)
    {
        if (target is HTMLHtmlElement && target._box == null)
            target = null;
        if (ReferenceEquals(target, _hover) && (_hover == null || _hover._connected))
            return;
        var old = _hover;
        if (old != null && !old._connected)
            old = null;
        _hover = target;
        var newChain = new List<Element>();
        for (Node? n = target; n is Element el; n = n._parent)
            newChain.Add(el);
        // after a drag started, the pointer stream is cancelled (pointercancel / out / leave were sent): no pointer boundary
        // events until the mouse really moves again (MouseMove re-enters)
        bool pointerEv = fire && !_pointerOut;
        // out / leave on the old chain
        if (fire && old != null)
        {
            if (pointerEv)
            {
                Fire(old, Mouse(new PointerEvent("pointerout"), old, 0, related: target));
                for (int i = 0; i < _hoverChain.Count; i++)
                    if (!newChain.Contains(_hoverChain[i]) && _hoverChain[i]._connected)
                        Fire(_hoverChain[i], Mouse(new PointerEvent("pointerleave"), _hoverChain[i], 0, related: target, bubbles: false, cancelable: false));
            }
            Fire(old, Mouse(new MouseEvent("mouseout"), old, 0, related: target));
            for (int i = 0; i < _hoverChain.Count; i++)
                if (!newChain.Contains(_hoverChain[i]) && _hoverChain[i]._connected)
                    Fire(_hoverChain[i], Mouse(new MouseEvent("mouseleave"), _hoverChain[i], 0, related: target, bubbles: false, cancelable: false));
        }
        foreach (var el in _hoverChain)
        if (!newChain.Contains(el))
            SetState(el, UiState.Hover, false);
        var entered = newChain.Where(el => !_hoverChain.Contains(el)).ToList();
        _hoverChain.Clear();
        _hoverChain.AddRange(newChain);
        foreach (var el in entered)
            SetState(el, UiState.Hover, true);
        if (fire && target != null)
        {
            if (pointerEv)
            {
                Fire(target, Mouse(new PointerEvent("pointerover"), target, 0, related: old));
                for (int i = entered.Count - 1; i >= 0; i--)
                    Fire(entered[i], Mouse(new PointerEvent("pointerenter"), entered[i], 0, related: old, bubbles: false, cancelable: false));
            }
            Fire(target, Mouse(new MouseEvent("mouseover"), target, 0, related: old));
            for (int i = entered.Count - 1; i >= 0; i--)
                Fire(entered[i], Mouse(new MouseEvent("mouseenter"), entered[i], 0, related: old, bubbles: false, cancelable: false));
        }
    }

    /// <summary>The first real mouse move after a drag: the pointer re-enters the hovered chain.</summary>
    private void PointerReenter()
    {
        _pointerOut = false;
        var t = _hover;
        if (t == null || !t._connected)
            return;
        Fire(t, Mouse(new PointerEvent("pointerover"), t, 0));
        for (int i = _hoverChain.Count - 1; i >= 0; i--)
            if (_hoverChain[i]._connected)
                Fire(_hoverChain[i], Mouse(new PointerEvent("pointerenter"), _hoverChain[i], 0, bubbles: false, cancelable: false));
    }

    private static void SetState(Element el, UiState s, bool on)
    {
        int bit = (int)s;
        bool has = (el._uiState & bit) != 0;
        if (has == on)
            return;
        el._uiState = on ? el._uiState | bit : el._uiState & ~bit;
        StyleEngine.UiStateChanged(el, s);
    }

    // ── mouse ────────────────────────────────────────────────────────────────────

    private void MouseMove(Document doc)
    {
        if (_dragging)
        {
            DragMove(doc);
            _lastMoveX = X;
            _lastMoveY = Y;
            return;
        }
        if (_scrollbar != null)
        {
            _scrollbar.MoveTo(X, Y);
            _lastMoveX = X;
            _lastMoveY = Y;
            return;
        }
        if (_dragArmed != null && (_buttons & 1) != 0 && (MathF.Abs(X - _dragStartX) > 4 || MathF.Abs(Y - _dragStartY) > 4))
        {
            StartDrag(doc);
            if (_dragging)
            {
                _lastMoveX = X;
                _lastMoveY = Y;
                return;
            }
        }
        var hit = Hit(doc);
        if (_capture == null)
            UpdateHover(doc, hit, fire: true);
        if (_pointerOut && (MathF.Abs(X - _lastMoveX) > 0 || MathF.Abs(Y - _lastMoveY) > 0))
            PointerReenter();
        var target = _capture != null && _capture._connected ? _capture : hit;
        if (_rangeDrag != null)
            SetRangeFromPointer(_rangeDrag);
        if (_textDrag != null)
            TextSelectTo(_textDrag);
        if (SelectionController.Dragging && (_buttons & 1) != 0)
            SelectionController.MouseDrag(doc, hit, X, Y);   // [dom-text]
        if (target != null)
        {
            Fire(target, Mouse(new PointerEvent("pointermove"), target, -1));
            if (!_compatSuppressed || _buttons == 0)
                Fire(target, Mouse(new MouseEvent("mousemove"), target, 0));
        }
        _lastMoveX = X;
        _lastMoveY = Y;
    }

    private void MouseDown(Document doc, int button)
    {
        if (button < 0)
            return;
        bool firstButton = _buttons == 0;
        _buttons |= ButtonBit(button);
        var hit = Hit(doc);
        UpdateHover(doc, hit, fire: true);
        var target = _capture != null && _capture._connected ? _capture : hit;
        // a click outside an open select popup closes it
        if (_popup != null && (target == null || !_popup.Root.contains(target)))
        {
            _popup.Close();
            _popup = null;
        }
        _downTarget[button] = target;
        _downOnUi = target != null && !IsPageSurface(target);
        if (target == null)
            return;
        bool disabled = IsDisabledControl(target);
        if (firstButton)
        {
            bool ok = Fire(target, Mouse(new PointerEvent("pointerdown"), target, button));
            _compatSuppressed = !ok;
        }
        bool allowDefault = true;
        if (!_compatSuppressed && !disabled)
            allowDefault = Fire(target, Mouse(new MouseEvent("mousedown"), target, button, detail: ClickDetail(button, peek: true)));
        if (button == 0)
        {
            foreach (var el in _activeChain)
                SetState(el, UiState.Active, false);
            _activeChain.Clear();
            for (Node? n = target; n is Element el; n = n._parent)
            {
                _activeChain.Add(el);
                SetState(el, UiState.Active, true);
            }
        }
        if (button == 0 && DOM.newerBrowserRules && ScrollbarPress.At(target, X, Y) is { } scrollbar)
        {
            _scrollbar = scrollbar;
            if (allowDefault)
                Focus(FocusableAncestor(target), fromPointer: true);
            return;
        }
        if (!allowDefault || disabled)
            return;
        if (_popup != null && _popup.Root.contains(target))
            return;   // inside an open select list: keep the focus
        // default actions: focus, caret, range, drag arming, select list, context menu
        if (button == 0)
        {
            var focusable = FocusableAncestor(target);
            // [dom-text] Chrome: focus first; while a field takes focus from the mouse its selection reads 0–0 (the frame selection
            // is not in it yet). A selection its focus handlers set survives the mousedown (no caret placement), with one more
            // select event when it differs from the field's selection before the click — Veil's select-all on focus
            bool newlyFocused = focusable != null && !ReferenceEquals(doc._active, focusable);
            var selBefore = focusable != null ? (SelStart(focusable), SelEnd(focusable), FieldVersion(focusable)) : default;
            if (newlyFocused && focusable != null && IsTextField(focusable))
                SetSelectionSilently(focusable, 0, 0);
            Focus(focusable, fromPointer: true);
            bool keptByHandler = newlyFocused && focusable != null && IsTextField(focusable) && FieldVersion(focusable) != selBefore.Item3;
            bool keptChanged = keptByHandler && (SelStart(focusable!) != selBefore.Item1 || SelEnd(focusable!) != selBefore.Item2);
            if (focusable is HTMLSelectElement ss && !ss.disabled)
            {
                bool wasOpen = _popup != null && ReferenceEquals(_popup.Select, ss);
                if (wasOpen)
                {
                    _popup!.Close();
                    _popup = null;
                }
                else
                    OpenPopup(ss);
                return;
            }
            if (focusable is HTMLInputElement inp && inp.type == "range" && !inp.disabled)
            {
                _rangeDrag = inp;
                SetRangeFromPointer(inp);
            }
            else if (keptByHandler)
            {
                if (keptChanged)
                    FieldSelectEvent(focusable!);
            }
            else if (focusable != null && IsTextField(focusable) && ReferenceEquals(focusable, target))
            {
                int idx = CaretFromPointer(focusable);
                int detail = ClickDetail(0, peek: true);
                if (detail == 2)
                    SelectWord(focusable, idx);
                else if (detail >= 3)
                    SetSelection(focusable, 0, ValueOf(focusable).Length);
                else if (_shift)
                    SetSelection(focusable, SelStart(focusable), idx);
                else
                    SetSelection(focusable, idx, idx);
                _textDrag = focusable;
                _textAnchor = detail >= 2 ? SelStart(focusable) : _shift ? SelStart(focusable) : idx;
            }
            var drag = DraggableAncestor(target);
            if (drag != null && _textDrag == null && _rangeDrag == null)
            {
                _dragArmed = drag;
                _dragStartX = X;
                _dragStartY = Y;
            }
            // [dom-text] page text: the click places / extends the document selection (a field's click moves it into the field)
            if (_textDrag != null)
                doc.getSelection().collapse(_textDrag._parent, Layout.TextPositions.IndexOf(_textDrag));
            else if (drag == null && _rangeDrag == null)
                SelectionController.MouseDown(doc, target, X, Y, ClickDetail(0, peek: true), _shift, 0);
        }
        if (button == 2)
        {
            if (!IsTextField(target))
                SelectionController.MouseDown(doc, target, X, Y, 1, _shift, 2);   // [dom-text] macOS: selects the word
            // macOS / Linux Chrome: contextmenu right after mousedown
            Fire(target, Mouse(new PointerEvent("contextmenu"), target, 2));
        }
    }

    private int _textAnchor;

    private int ClickDetail(int button, bool peek)
    {
        bool near = MathF.Abs(X - _lastClickX) < 5 && MathF.Abs(Y - _lastClickY) < 5 && DOM.Now - _lastClickTime < 500;
        int count = near ? _clickCount + 1 : 1;
        if (!peek)
        {
            _clickCount = count;
            _lastClickTime = DOM.Now;
            _lastClickX = X;
            _lastClickY = Y;
        }
        return count;
    }

    private static readonly bool _clickLog = Environment.GetEnvironmentVariable("BDV_DOM_CLICKLOG") == "1";
    private static string Desc(Element? e) => e == null ? "null" : e.tagName.ToLowerInvariant() + (e.className.Length > 0 ? "." + e.className.Replace(' ', '.') : "") + (e._connected ? "" : "(detached)");
    private void MouseUp(Document doc, int button)
    {
        if (button < 0)
            return;
        _buttons &= ~ButtonBit(button);
        if (_dragging)
        {
            if (button == 0)
                EndDrag(doc, cancelled: false);
            return;
        }
        _dragArmed = null;
        var hit = Hit(doc);
        var target = _capture != null && _capture._connected ? _capture : hit;
        if (button == 0 && _scrollbar != null)
        {
            // the bar's box hears of the release wherever the pointer is, and no click follows
            target = _scrollbar.Element;
            _scrollbar = null;
            _downTarget[0] = null;
        }
        var range = _rangeDrag;
        _rangeDrag = null;
        _textDrag = null;
        if (button == 0)
            SelectionController.MouseUp();   // [dom-text]
        if (button == 0)
        {
            foreach (var el in _activeChain)
                SetState(el, UiState.Active, false);
            _activeChain.Clear();
        }
        if (target != null)
        {
            if (_buttons == 0)
                Fire(target, Mouse(new PointerEvent("pointerup"), target, button));
            bool disabled = IsDisabledControl(target);
            if (!_compatSuppressed && !disabled)
                Fire(target, Mouse(new MouseEvent("mouseup"), target, button));
            // click on the nearest common ancestor of the down and up targets
            var down = _downTarget[button];
            var clickTarget = down != null && down._connected ? CommonAncestor(down, target) : null;
            if (_clickLog)
                Console.Error.WriteLine($"[dom] mouseup b{button} at {X},{Y} hit={Desc(hit)} target={Desc(target)} down={Desc(down)} click={Desc(clickTarget)} compatSuppressed={_compatSuppressed}");
            if (clickTarget != null && !IsDisabledControl(clickTarget))
            {
                if (button == 0)
                {
                    int detail = ClickDetail(0, peek: false);
                    var ev = Mouse(new PointerEvent("click"), clickTarget, 0, detail: detail);
                    DispatchClick(clickTarget, ev);
                    if (detail == 2)
                        Fire(clickTarget, Mouse(new MouseEvent("dblclick"), clickTarget, 0, detail: 2));
                }
                else
                    Fire(clickTarget, Mouse(new PointerEvent("auxclick"), clickTarget, button, detail: 1));
            }
        }
        if (range != null)
        {
            Fire(range, new DomEvent("change", new EventInit { bubbles = true }));
        }
        if (_buttons == 0)
        {
            if (_capture != null)
                ReleaseCapture(_capture);
            _compatSuppressed = false;
            _downOnUi = false;
        }
        _downTarget[button] = null;
        _hoverDirty = true;
    }

    private static Element? FirstSummary(Element details)
    {
        for (var c = details._first; c != null; c = c._next)
        if (c is Element ce && ce.localName == "summary")
            return ce;
        return null;
    }

    private static Element? CommonAncestor(Element a, Element b)
    {
        var set = new HashSet<Node>();
        for (Node? n = a; n != null; n = n._parent)
            set.Add(n);
        for (Node? n = b; n != null; n = n._parent)
        if (set.Contains(n) && n is Element e)
            return e;
        return null;
    }

    private void Wheel(Document doc, float sx, float sy)
    {
        var target = Hit(doc);
        if (target == null)
            return;
        double dx = -sx * WheelPixels, dy = -sy * WheelPixels;
        if (_shift && dx == 0)
        {
            dx = dy;
            dy = 0;
        }
        var ev = Mouse(new WheelEvent("wheel"), target, 0);
        ev.deltaX = dx;
        ev.deltaY = dy;
        ev.deltaMode = 0;
        if (!Fire(target, ev))
            return;
        // default: scroll the nearest scroll container that can move in that direction — [scroll] up the containing-block
        // chain (Chrome's scroll chain: a fixed overlay over a scrolled page does not scroll the page)
        LayoutBox? first = null;
        for (Node? n = target; n is Element te; n = n._parent)
        if (te._box != null)
        {
            first = te._box;
            break;
        }
        for (var b = first; b != null; b = LayoutEngine.ChainUp(b))
        {
            if (!b.IsScroller || b.Element is not { } el)
                continue;
            float cw = b.W - b.BorderL - b.BorderR, ch = b.H - b.BorderT - b.BorderB;
            bool canY = dy != 0 && b.ScrollH > ch + 0.5f && b.Style.OverflowY is Overflow.Auto or Overflow.Scroll
                        && (dy > 0 ? el._scrollY < b.ScrollH - ch - 0.5f : el._scrollY > 0);
            bool canX = dx != 0 && b.ScrollW > cw + 0.5f && b.Style.OverflowX is Overflow.Auto or Overflow.Scroll
                        && (dx > 0 ? el._scrollX < b.ScrollW - cw - 0.5f : el._scrollX > 0);
            if (!canX && !canY)
                continue;
            Geometry.SetScroll(el, canX ? el._scrollX + dx : null, canY ? el._scrollY + dy : null);
            _hoverDirty = true;
            return;
        }
    }

    // ── pointer capture ──────────────────────────────────────────────────────────

    internal void SetCapture(Element el)
    {
        if (ReferenceEquals(_capture, el))
            return;
        if (_capture != null)
            ReleaseCapture(_capture);
        _capture = el;
        Fire(el, Mouse(new PointerEvent("gotpointercapture"), el, 0, cancelable: false));
    }

    internal void ReleaseCapture(Element el)
    {
        if (!ReferenceEquals(_capture, el))
            return;
        _capture = null;
        Fire(el, Mouse(new PointerEvent("lostpointercapture"), el, 0, cancelable: false));
        _hoverDirty = true;
    }

    // ── click default actions ────────────────────────────────────────────────────

    /// <summary><c>el.click()</c>: an untrusted click with the element's activation behaviour (Chrome: detail 0, pointerId -1,
    /// pointerType ""). With <paramref name="underlying"/> (a label forwarding its click to its control): that click's
    /// coordinates, detail and trust.</summary>
    internal void SyntheticClick(Element el, MouseEvent? underlying = null)
    {
        if (IsDisabledControl(el))
            return;
        var ev = new PointerEvent("click") { bubbles = true, cancelable = true, composed = true, detail = 0, pointerId = -1, pointerType = "" };
        if (underlying != null)
        {
            ev.detail = underlying.detail;
            ev.isTrusted = underlying.isTrusted;
            ev.clientX = underlying.clientX;
            ev.clientY = underlying.clientY;
            ev.screenX = underlying.screenX;
            ev.screenY = underlying.screenY;
            ev.pageX = underlying.pageX;
            ev.pageY = underlying.pageY;
            ev.button = underlying.button;
            ev.buttons = underlying.buttons;
            ev.altKey = underlying.altKey;
            ev.ctrlKey = underlying.ctrlKey;
            ev.metaKey = underlying.metaKey;
            ev.shiftKey = underlying.shiftKey;
            if (underlying is PointerEvent up)
            {
                ev.pointerId = up.pointerId;
                ev.pointerType = up.pointerType;
            }
        }
        DispatchClick(el, ev);
    }

    /// <summary>[dom-fixes] A click from the keyboard (Enter / Space on a button, Enter on a link, implicit submission's default
    /// button): trusted, no mousedown / mouseup, detail 0, pointerId -1, pointerType "", at (0, 0) — Chrome's simulated click.</summary>
    internal void KeyboardClick(Element el)
    {
        if (IsDisabledControl(el))
            return;
        var ev = new PointerEvent("click")
        {
            bubbles = true,
            cancelable = true,
            composed = true,
            isTrusted = true,
            detail = 0,
            pointerId = -1,
            pointerType = "",
            shiftKey = _shift,
            ctrlKey = _ctrl,
            altKey = _alt,
            metaKey = _meta
        };
        DispatchClick(el, ev);
    }

    private void DispatchClick(Element target, MouseEvent ev)
    {
        // activation target: the target or its nearest ancestor with activation behaviour
        HTMLInputElement? box = null;
        bool oldChecked = false;
        for (Node? n = target; n is Element e; n = n._parent)
            if (e is HTMLInputElement i && i.type is "checkbox" or "radio")
            {
                box = i;
                break;
            }
            else if (e is HTMLButtonElement or HTMLLabelElement or HTMLAnchorElement or HTMLSelectElement)
                break;
        if (box != null)
        {
            // legacy-pre-activation: toggle before the event, undo if cancelled
            oldChecked = box.@checked;
            if (box.type == "checkbox")
                box.@checked = !oldChecked;
            else
                box.@checked = true;
        }
        bool ok = target.dispatchEvent(ev);
        if (box != null)
        {
            if (!ok)
            {
                box.@checked = oldChecked;
                return;
            }
            if (box.@checked != oldChecked)
            {
                Fire(box, new InputEvent("input") { bubbles = true, composed = true, isTrusted = ev.isTrusted });
                Fire(box, new DomEvent("change") { bubbles = true, isTrusted = ev.isTrusted });
            }
            return;
        }
        if (!ok)
            return;
        // [dom-fixes] a submit / reset button's activation behaviour: submits / resets its form (after the click's listeners)
        for (Node? n = target; n is Element e; n = n._parent)
        {
            if (e is HTMLButtonElement or HTMLInputElement { type: "submit" or "image" or "reset" })
            {
                FormControls.Activate((HTMLElement)e, ev);
                return;
            }
            if (e is HTMLInputElement or HTMLSelectElement or HTMLTextAreaElement or HTMLLabelElement || e is HTMLAnchorElement a && a.hasAttribute("href"))
                break;
        }
        // [dom-text] summary activation: toggles its details (not when the click is on interactive content inside it)
        for (Node? n = target; n is Element e; n = n._parent)
        {
            if (e is HTMLAnchorElement { } ae && ae.hasAttribute("href") || e is HTMLButtonElement or HTMLInputElement or HTMLSelectElement or HTMLTextAreaElement or HTMLLabelElement)
                break;
            if (e.localName == "summary" && e._parent is HTMLDetailsElement det && FirstSummary(det) == e)
            {
                det.open = !det.open;
                return;
            }
        }
        for (Node? n = target; n is Element e; n = n._parent)
        {
            if (e is HTMLLabelElement label)
            {
                var c = label.control;
                if (c != null && !c.contains(target))
                {
                    if (c is HTMLInputElement ci && ci.type is "checkbox" or "radio" or "submit" or "image" or "reset" or "button" || c is HTMLButtonElement)
                        SyntheticClick(c, ev);
                    Focus(c, fromPointer: true);
                }
                return;
            }
            if (e is HTMLButtonElement)
                return;
        }
    }

    // ── focus ────────────────────────────────────────────────────────────────────

    private static Element? FocusableAncestor(Element? e)
    {
        for (var n = e; n != null; n = n._parent as Element)
            if (n is HTMLElement h && h.IsFocusable && !h.IsDisabled)
                return n;
        return null;
    }

    internal void Focus(Element? el, bool fromPointer)
    {
        var doc = el?.OwnerDocOrSelf() ?? DOM.document;
        var old = doc._active;
        if (old != null && !old._connected)
            old = null;
        if (ReferenceEquals(old, el))
            return;
        if (el != null && (!el._connected || el is HTMLElement { IsFocusable: false } && !fromPointer))
            return;
        if (old != null)
        {
            CommitChange(old);
            doc._active = null;
            // a text field that loses focus shows the start of its value again (Chrome: scrollLeft 0 after blur)
            if (old is HTMLInputElement { _textScroll: > 0 } oi)
            {
                oi._textScroll = 0;
                DOM.OnReplacedContentChanged(oi, sizeChanged: false);
            }
            SetState(old, UiState.Focus, false);
            SetState(old, UiState.FocusVisible, false);
            for (Node? n = old; n is Element a; n = n._parent)
                SetState(a, UiState.FocusWithin, false);
            Fire(old, new FocusEvent("blur") { relatedTarget = el, isTrusted = true, composed = true });
            Fire(old, new FocusEvent("focusout") { bubbles = true, relatedTarget = el, isTrusted = true, composed = true });
            if (_popup != null && _popup.Select == old)
            {
                _popup.Close();
                _popup = null;
            }
        }
        doc._active = el;
        if (el == null)
            return;
        SetState(el, UiState.Focus, true);
        if (!fromPointer || IsTextField(el))
            SetState(el, UiState.FocusVisible, true);
        for (Node? n = el; n is Element a; n = n._parent)
            SetState(a, UiState.FocusWithin, true);
        _focusValue = el is HTMLInputElement i && i.IsTextLike ? i.value : el is HTMLTextAreaElement t ? t.value : null;
        Fire(el, new FocusEvent("focus") { relatedTarget = old, isTrusted = true, composed = true });
        Fire(el, new FocusEvent("focusin") { bubbles = true, relatedTarget = old, isTrusted = true, composed = true });
    }

    private void CommitChange(Element el)
    {
        if (_focusValue == null)
            return;
        string? now = el is HTMLInputElement i && i.IsTextLike ? i.value : el is HTMLTextAreaElement t ? t.value : null;
        if (now != null && now != _focusValue)
        {
            _focusValue = now;
            Fire(el, new DomEvent("change") { bubbles = true, isTrusted = true });
        }
    }

    private static bool IsTextField(Element e) => e is HTMLInputElement { IsTextLike: true, disabled: false } || e is HTMLTextAreaElement { disabled: false }
                                                 || e is HTMLElement { isContentEditable: true };

    private static void FocusNext(Document doc, bool back)
    {
        var all = new List<HTMLElement>();
        foreach (var n in DOM.Walk(doc.documentElement))
            if (n is HTMLElement h && h.IsFocusable && !h.IsDisabled && h.tabIndex >= 0 && Layout.Geometry.RenderedBox(h) != null)
                all.Add(h);
        if (all.Count == 0)
            return;
        // tabindex > 0 first (ascending), then 0 in tree order
        var ordered = all.Where(h => h.tabIndex > 0).OrderBy(h => h.tabIndex).Concat(all.Where(h => h.tabIndex == 0)).ToList();
        int i = doc._active is HTMLElement cur ? ordered.IndexOf(cur) : -1;
        int next = back ? (i <= 0 ? ordered.Count - 1 : i - 1) : (i + 1) % ordered.Count;
        DOM.Input.Focus(ordered[next], fromPointer: false);
        if (ordered[next] is HTMLInputElement ti && ti.IsTextLike)
            ti.select();
    }

    private static Element? DraggableAncestor(Element? e)
    {
        for (var n = e; n != null; n = n._parent as Element)
        {
            // draggable="false" only makes that element itself not draggable: the walk continues to its ancestors (Blink)
            if (n is HTMLElement h && h.draggable)
                return h;
        }
        return null;
    }

    // ── drag and drop ────────────────────────────────────────────────────────────

    private DragEvent DragEv(string type, Element target, bool cancelable = true)
    {
        var ev = Mouse(new DragEvent(type), target, 0, cancelable: cancelable);
        ev.dataTransfer = _dt;
        return ev;
    }

    private void StartDrag(Document doc)
    {
        var src = _dragArmed!;
        _dragArmed = null;
        if (!src._connected)
            return;
        _dt = new DataTransfer { effectAllowed = "uninitialized" };
        // the drag start position is where the press happened
        float cx = X, cy = Y;
        X = _dragStartX;
        Y = _dragStartY;
        bool ok = Fire(src, DragEv("dragstart", src));
        X = cx;
        Y = cy;
        if (!ok)
        {
            _dt = null;
            return;
        }
        if (_dt.effectAllowed == "uninitialized")
            _dt.effectAllowed = "all";
        _dragging = true;
        _dragSource = src;
        // the pointer stream ends when a drag starts (Pointer Events: pointercancel, then pointerout / pointerleave)
        var pt = _capture != null && _capture._connected ? _capture : _downTarget[0] is { _connected: true } dt0 ? dt0 : _hover;
        if (pt != null && pt._connected)
        {
            Fire(pt, Mouse(new PointerEvent("pointercancel"), pt, 0, cancelable: false));
            Fire(pt, Mouse(new PointerEvent("pointerout"), pt, 0));
            for (Node? n = pt; n is Element pe; n = n._parent)
                if (pe._connected)
                    Fire(pe, Mouse(new PointerEvent("pointerleave"), pe, 0, bubbles: false, cancelable: false));
            _pointerOut = true;
        }
        // :active and hover freeze while dragging (Chrome)
        foreach (var el in _activeChain)
            SetState(el, UiState.Active, false);
        _activeChain.Clear();
        var img = _dt.DragImage ?? src;
        DragImageElement = img;
        if (_dt.DragImage != null)
        {
            DragImageX = (float)_dt.DragImageX;
            DragImageY = (float)_dt.DragImageY;
        }
        else
        {
            var r = Geometry.BoundingClientRect(src);
            DragImageX = _dragStartX - (float)r.x;
            DragImageY = _dragStartY - (float)r.y;
        }
        DragMove(doc);
    }

    private Element? _dragSource;

    private void DragMove(Document doc)
    {
        if (_dragSource == null)
            return;
        Fire(_dragSource, DragEv("drag", _dragSource));
        var hit = Hit(doc);
        if (!ReferenceEquals(hit, _dragOver))
        {
            var old = _dragOver;
            _dragOver = hit;
            if (hit != null)
                Fire(hit, DragEv("dragenter", hit));
            if (old != null && old._connected)
                Fire(old, DragEv("dragleave", old, cancelable: false));
        }
        DragOverTick(doc);
    }

    private void DragOverTick(Document doc)
    {
        _lastDragOver = DOM.Now;
        var t = _dragOver;
        if (t == null || !t._connected || _dt == null)
        {
            _dropAllowed = false;
            return;
        }
        _dt.dropEffect = _dt.effectAllowed switch
        {
            "copy" or "copyLink" or "copyMove" => "copy",
            "link" or "linkMove" => "link",
            _ => "move"
        };
        bool notCancelled = Fire(t, DragEv("dragover", t));
        _dropAllowed = !notCancelled && _dt.dropEffect != "none";
        _dropEffect = _dropAllowed ? _dt.dropEffect : "none";
    }

    private void EndDrag(Document doc, bool cancelled)
    {
        var src = _dragSource;
        var t = _dragOver;
        if (!cancelled && _dropAllowed && t != null && t._connected && _dt != null)
        {
            _dt.dropEffect = _dropEffect;
            bool notCancelled = Fire(t, DragEv("drop", t));
            if (notCancelled)
                _dropEffect = "none";   // nobody handled the drop
        }
        else
        {
            _dropEffect = "none";
            if (t != null && t._connected)
                Fire(t, DragEv("dragleave", t, cancelable: false));
        }
        if (_dt != null)
            _dt.dropEffect = _dropEffect;
        if (src != null && src._connected)
            Fire(src, DragEv("dragend", src, cancelable: false));
        _dragging = false;
        _dragSource = null;
        _dragOver = null;
        _dt = null;
        DragImageElement = null;
        _compatSuppressed = false;
        _downOnUi = false;
        _hoverDirty = true;
    }

    // ── keyboard ─────────────────────────────────────────────────────────────────

    private void Modifiers(Key k, bool down)
    {
        switch (k)
        {
            case Key.ShiftLeft or Key.ShiftRight:
                _shift = down;
                break;
            case Key.ControlLeft or Key.ControlRight:
                _ctrl = down;
                break;
            case Key.AltLeft or Key.AltRight:
                _alt = down;
                break;
            case Key.SuperLeft or Key.SuperRight:
                _meta = down;
                break;
        }
    }

    private KeyboardEvent KeyEv(string type, Key k, bool repeat)
    {
        var (key, code, keyCode, location) = KeyNames.Of(k, _shift);
        return new KeyboardEvent(type)
        {
            bubbles = true,
            cancelable = true,
            composed = true,
            isTrusted = true,
            key = key,
            code = code,
            keyCode = keyCode,
            location = location,
            repeat = repeat,
            shiftKey = _shift,
            ctrlKey = _ctrl,
            altKey = _alt,
            metaKey = _meta,
        };
    }

    /// <summary>[dom-fixes] A keypress: <c>key</c> the character ("Enter" for Enter), <c>charCode</c> = <c>keyCode</c> = its code,
    /// <c>code</c> the physical key of the last keydown.</summary>
    private KeyboardEvent KeyPressEv(string key, string chars)
    {
        int cc = char.ConvertToUtf32(chars, 0);
        return new KeyboardEvent("keypress")
        {
            bubbles = true,
            cancelable = true,
            composed = true,
            isTrusted = true,
            key = key,
            code = _lastKeyCode,
            keyCode = cc,
            charCode = cc,
            shiftKey = _shift,
            ctrlKey = _ctrl,
            altKey = _alt,
            metaKey = _meta,
        };
    }
    private string _lastKeyCode = "";

    private Element KeyTarget(Document doc) => doc._active is { _connected: true } a ? a : (Element?)doc.body ?? doc.documentElement;

    private bool _spaceArmed;

    private void KeyDown(Document doc, Key k, bool repeat)
    {
        Modifiers(k, true);
        // Escape releases a pointer lock (and is not delivered, like Chrome's lock exit)
        if (k == Key.Escape && doc.pointerLockElement != null)
        {
            doc.exitPointerLock();
            _lockX = float.NaN;
            return;
        }
        var target = KeyTarget(doc);
        if (_dragging && k == Key.Escape)
        {
            EndDrag(doc, cancelled: true);
            return;
        }
        // the popup may close itself while handling the key (Enter / Escape / Tab → Close → PopupClosed nulls _popup)
        if (_popup is { } pk && pk.KeyDown(k))
        {
            if (!pk.Open && ReferenceEquals(_popup, pk))
                _popup = null;
            return;
        }
        var kd = KeyEv("keydown", k, repeat);
        _lastKeyCode = kd.code;
        bool ok = Fire(target, kd);
        _suppressChars = !ok;
        if (!ok)
            return;
        DefaultKey(doc, target, k);
    }

    private void KeyUp(Document doc, Key k)
    {
        var target = KeyTarget(doc);
        bool ok = Fire(target, KeyEv("keyup", k, false));
        Modifiers(k, false);
        if (k == Key.Space && _spaceArmed)
        {
            _spaceArmed = false;
            if (ok && target is HTMLButtonElement or HTMLInputElement { type: "checkbox" or "radio" or "button" or "submit" or "reset" or "image" })
                KeyboardClick(target);
        }
    }

    private bool Cmd => OperatingSystem.IsMacOS() ? _meta : _ctrl;

    private void DefaultKey(Document doc, Element target, Key k)
    {
        if (k == Key.Tab)
        {
            FocusNext(doc, _shift);
            _suppressChars = true;
            return;
        }
        if (k is Key.Enter or Key.KeypadEnter)
        {
            // [dom-fixes] Enter on a link clicks it on keydown (Blink: no keypress follows); everywhere else a keypress (charCode 13)
            // comes first and its default action does the rest (text fields: line break / implicit submission; buttons: click)
            if (target is HTMLAnchorElement a && a.hasAttribute("href"))
            {
                KeyboardClick(target);
                return;
            }
            if (!_meta && !Fire(target, KeyPressEv("Enter", "\r")))
                return;
        }
        if (IsTextField(target) && target is HTMLInputElement or HTMLTextAreaElement)
        {
            EditKey(target, k);
            return;
        }
        // [dom-text] the page selection: Cmd+C copies it (a cancelable copy event first), Cmd+A selects all
        if (Cmd && k == Key.C)
        {
            SelectionController.Copy(doc);
            _suppressChars = true;
            return;
        }
        if (Cmd && k == Key.X)
        {
            SelectionController.Copy(doc, cut: true);
            _suppressChars = true;
            return;
        }
        if (Cmd && k == Key.A)
        {
            SelectionController.SelectAll(doc);
            _suppressChars = true;
            return;
        }
        switch (target)
        {
            case HTMLButtonElement or HTMLInputElement { type: "button" or "submit" or "reset" or "image" } when k is Key.Enter or Key.KeypadEnter:
                KeyboardClick(target);
                break;
            case HTMLButtonElement or HTMLInputElement { type: "checkbox" or "radio" or "button" or "submit" or "reset" or "image" } when k == Key.Space:
                _spaceArmed = true;
                break;   // (the space's keypress still fires, like Chrome; the click comes on keyup)
            case HTMLInputElement { type: "checkbox" or "radio" or "range" } ci when k is Key.Enter or Key.KeypadEnter:
                // [dom-fixes] Enter in a non-text control: implicit submission (the default button only)
                if (FormControls.FormOwner(ci) is { } cf)
                    FormControls.SubmitImplicitly(cf, fromTrigger: false);
                break;
            case HTMLInputElement { type: "range" } r when !r.disabled:
                {
                    double v = r.valueAsNumber, st = r.StepValue > 0 ? r.StepValue : 1;
                    double nv = k switch
                    {
                        Key.Right or Key.Up => v + st,
                        Key.Left or Key.Down => v - st,
                        Key.Home => r.MinValue,
                        Key.End => r.MaxValue,
                        Key.PageUp => v + st * 10,
                        Key.PageDown => v - st * 10,
                        _ => double.NaN,
                    };
                    if (double.IsNaN(nv))
                        break;
                    SetRangeValue(r, nv, commit: true);
                    break;
                }
            case HTMLSelectElement s when !s.disabled:
                {
                    if (k is Key.Up or Key.Down)
                    {
                        int i = s.selectedIndex + (k == Key.Down ? 1 : -1);
                        if (i >= 0 && i < s.length)
                        {
                            s.selectedIndex = i;
                            FireInputChange(s);
                        }
                    }
                    else if (k == Key.Space)
                        OpenPopup(s);
                    else if (k is Key.Enter or Key.KeypadEnter && FormControls.FormOwner(s) is { } sf)
                        FormControls.SubmitImplicitly(sf, fromTrigger: false);   // [dom-fixes] Chrome (macOS): Enter does not open the list
                    break;
                }
        }
    }

    private static void FireInputChange(Element e)
    {
        Fire(e, new InputEvent("input") { bubbles = true, composed = true, isTrusted = true });
        Fire(e, new DomEvent("change") { bubbles = true, isTrusted = true });
    }

    private void Char(Document doc, int c)
    {
        if (_suppressChars)
            return;
        if (c < 32 || c == 127 || (c >= 0xF700 && c <= 0xF8FF))
            return;   // control / macOS function-key private use
        if (Cmd || (_ctrl && !_alt))
            return;
        var target = KeyTarget(doc);
        // [dom-fixes] keypress (after keydown, before beforeinput, like Chrome); cancelling it stops the insertion
        var ch = char.ConvertFromUtf32(c);
        if (!Fire(target, KeyPressEv(ch, ch)))
            return;
        if (!IsTextField(target) || target is not (HTMLInputElement or HTMLTextAreaElement))
            return;
        if (target is HTMLInputElement { readOnly: true } || target is HTMLTextAreaElement { readOnly: true })
            return;
        var s = char.ConvertFromUtf32(c);
        if (target is HTMLInputElement { type: "number" } && !(char.IsDigit(s[0]) || s is "." or "-" or "+" or "e" or "E"))
            return;
        InsertText(target, s, "insertText");
    }

    // ── text editing ─────────────────────────────────────────────────────────────

    private static string ValueOf(Element e) => e switch { HTMLInputElement i => i._value ?? i.value, HTMLTextAreaElement t => t.value, _ => "" };
    private static int SelStart(Element e) => e switch { HTMLInputElement i => i._selStart, HTMLTextAreaElement t => t._selStart, _ => 0 };
    private static int SelEnd(Element e) => e switch { HTMLInputElement i => i._selEnd, HTMLTextAreaElement t => t._selEnd, _ => 0 };

    /// <summary>[dom-text] A field's selection set without events (what Chrome's selectionStart / End read while it takes focus).</summary>
    private static void SetSelectionSilently(Element e, int a, int b)
    {
        if (e is HTMLInputElement i)
        {
            i._selStart = a;
            i._selEnd = b;
        }
        else if (e is HTMLTextAreaElement t)
        {
            t._selStart = a;
            t._selEnd = b;
        }
    }

    private static void SetSelection(Element e, int a, int b)
    {
        int n = ValueOf(e).Length;
        a = Math.Clamp(a, 0, n);
        b = Math.Clamp(b, 0, n);
        int s0 = Math.Min(a, b), s1 = Math.Max(a, b);
        if (s1 > s0 && (SelStart(e) != s0 || SelEnd(e) != s1))
            FieldSelectEvent(e);   // [dom-text]
        switch (e)
        {
            case HTMLInputElement i:
                i._selStart = s0;
                i._selEnd = s1;
                i._selDir = b < a ? "backward" : "forward";
                break;
            case HTMLTextAreaElement t:
                t._selStart = s0;
                t._selEnd = s1;
                break;
        }
    }

    /// <summary>[dom-text] HTML: a text field whose selected text changed fires <c>select</c> (a task, coalesced per field) and
    /// the document's <c>selectionchange</c>.</summary>
    internal static void FieldSelectEvent(Element e)
    {
        // one task per change (Chrome does not coalesce select events)
        DOM.Timers.Add(() => { if (e._connected) e.dispatchEvent(new DomEvent("select", new EventInit { bubbles = true }) { isTrusted = true }); }, 0, repeat: false);
        e.OwnerDocOrSelf().getSelection().FieldChanged();
    }

    /// <summary>[dom-text] A field's selection-change counter (API changes bump it): did a handler change the selection?</summary>
    private static int FieldVersion(Element e) => e switch { HTMLInputElement i => i._selVersion, HTMLTextAreaElement t => t._selVersion, _ => 0 };

    private static void SetRaw(Element e, string v)
    {
        switch (e)
        {
            case HTMLInputElement i:
                i._value = i.type == "number" ? v : v.Replace("\r", "").Replace("\n", "");
                i._userEdited = true;   // [dom-fixes] (tooLong / tooShort)
                DOM.OnFormStateChanged(i);
                break;
            case HTMLTextAreaElement t:
                t._value = v;
                t._userEdited = true;
                DOM.OnFormStateChanged(t);
                break;
        }
    }

    private void InsertText(Element e, string text, string inputType)
    {
        var v = ValueOf(e);
        int s0 = Math.Min(SelStart(e), v.Length), s1 = Math.Min(SelEnd(e), v.Length);
        if (e is HTMLInputElement i && i.maxLength >= 0 && v.Length - (s1 - s0) + text.Length > i.maxLength)
            text = text[..Math.Max(0, i.maxLength - (v.Length - (s1 - s0)))];
        string? data = inputType == "insertLineBreak" ? null : text;   // [dom-fixes] Chrome: no data for a line break
        var before = new InputEvent("beforeinput") { bubbles = true, cancelable = true, composed = true, isTrusted = true, data = data, inputType = inputType };
        if (!Fire(e, before))
            return;
        var nv = v[..s0] + text + v[s1..];
        SetRaw(e, nv);
        SetSelection(e, s0 + text.Length, s0 + text.Length);
        Fire(e, new InputEvent("input") { bubbles = true, composed = true, isTrusted = true, data = data, inputType = inputType });
        _blinkReset = DOM.Now;
    }

    private void DeleteRange(Element e, int a, int b, string inputType)
    {
        var v = ValueOf(e);
        a = Math.Clamp(a, 0, v.Length);
        b = Math.Clamp(b, 0, v.Length);
        if (a == b)
            return;
        if (a > b)
            (a, b) = (b, a);
        var before = new InputEvent("beforeinput") { bubbles = true, cancelable = true, composed = true, isTrusted = true, inputType = inputType };
        if (!Fire(e, before))
            return;
        SetRaw(e, v[..a] + v[b..]);
        SetSelection(e, a, a);
        Fire(e, new InputEvent("input") { bubbles = true, composed = true, isTrusted = true, inputType = inputType });
    }

    private double _blinkReset;

    private static int WordLeft(string v, int i)
    {
        while (i > 0 && !char.IsLetterOrDigit(v[i - 1]))
            i--;
        while (i > 0 && char.IsLetterOrDigit(v[i - 1]))
            i--;
        return i;
    }

    private static int WordRight(string v, int i)
    {
        while (i < v.Length && !char.IsLetterOrDigit(v[i]))
            i++;
        while (i < v.Length && char.IsLetterOrDigit(v[i]))
            i++;
        return i;
    }

    private void EditKey(Element e, Key k)
    {
        var v = ValueOf(e);
        int s0 = Math.Min(SelStart(e), v.Length), s1 = Math.Min(SelEnd(e), v.Length);
        bool sel = s1 > s0;
        bool word = OperatingSystem.IsMacOS() ? _alt : _ctrl;
        bool line = OperatingSystem.IsMacOS() && _meta;
        bool ro = e is HTMLInputElement { readOnly: true } || e is HTMLTextAreaElement { readOnly: true };
        // caret end that moves (the focus of the selection)
        bool backward = e is HTMLInputElement { _selDir: "backward" };
        int focus = backward ? s0 : s1, anchor = backward ? s1 : s0;
        void Move(int to)
        {
            to = Math.Clamp(to, 0, v.Length);
            if (_shift)
                SetSelection(e, anchor, to);
            else
                SetSelection(e, to, to);
            DOM.OnFormStateChanged(e);
        }
        switch (k)
        {
            case Key.Backspace:
                if (ro)
                    return;
                if (sel)
                    DeleteRange(e, s0, s1, "deleteContentBackward");
                else
                    DeleteRange(e, line ? 0 : word ? WordLeft(v, s0) : s0 - (s0 > 1 && char.IsLowSurrogate(v[s0 - 1]) ? 2 : 1), s0, "deleteContentBackward");
                return;
            case Key.Delete:
                if (ro)
                    return;
                if (sel)
                    DeleteRange(e, s0, s1, "deleteContentForward");
                else
                    DeleteRange(e, s0, line ? v.Length : word ? WordRight(v, s0) : s0 + 1, "deleteContentForward");
                return;
            case Key.Left:
                if (!_shift && sel && !word && !line)
                {
                    Move(s0);
                    return;
                }
                Move(line ? 0 : word ? WordLeft(v, focus) : focus - 1);
                return;
            case Key.Right:
                if (!_shift && sel && !word && !line)
                {
                    Move(s1);
                    return;
                }
                Move(line ? v.Length : word ? WordRight(v, focus) : focus + 1);
                return;
            case Key.Home:
                Move(0);
                return;
            case Key.End:
                Move(v.Length);
                return;
            case Key.Up or Key.Down:
                if (e is HTMLInputElement { type: "number" } n && !ro)
                {
                    if (k == Key.Up)
                        n.stepUp();
                    else
                        n.stepDown();
                    FireInputChange(n);
                    return;
                }
                if (e is HTMLInputElement)
                {
                    Move(k == Key.Up ? 0 : v.Length);
                    return;
                }
                // [dom-fixes] a textarea: the visual line above / below, at the caret's x
                if (e is HTMLTextAreaElement tav && e._box is { } tb)
                {
                    Move(Paint.Controls.TextAreaVertical(tb, tav, focus, k == Key.Up ? -1 : 1));
                    return;
                }
                return;
            case Key.Enter or Key.KeypadEnter:
                if (e is HTMLTextAreaElement && !ro)
                {
                    InsertText(e, "\n", "insertLineBreak");
                    return;
                }
                if (e is HTMLInputElement inp)
                {
                    // [dom-fixes] Chrome: a (cancelable) beforeinput insertLineBreak that inserts nothing, then the pending change
                    // event, then implicit submission of the field's form
                    if (!ro && !Fire(e, new InputEvent("beforeinput") { bubbles = true, cancelable = true, composed = true, isTrusted = true, data = null, inputType = "insertLineBreak" }))
                        return;
                    CommitChange(e);
                    if (FormControls.FormOwner(inp) is { } form)
                        FormControls.SubmitImplicitly(form, FormControls.BlocksImplicitSubmission(inp));
                    return;
                }
                CommitChange(e);
                return;
            case Key.A when Cmd:
                SetSelection(e, 0, v.Length);
                DOM.OnFormStateChanged(e);
                _suppressChars = true;
                return;
            case Key.C when Cmd:
                // [dom-text] a copy event first (cancelable, clipboardData) like Chrome
                if (sel && e is not HTMLInputElement { type: "password" })
                    SelectionController.Copy(e.OwnerDocOrSelf());
                _suppressChars = true;
                return;
            case Key.X when Cmd:
                if (sel && !ro && e is not HTMLInputElement { type: "password" } && SelectionController.Copy(e.OwnerDocOrSelf(), cut: true))
                    DeleteRange(e, s0, s1, "deleteByCut");
                _suppressChars = true;
                return;
            case Key.V when Cmd:
                if (!ro)
                {
                    var t = BdvEngine.Gui.Clipboard.GetText() ?? "";
                    if (e is HTMLInputElement)
                        t = t.Replace("\r", "").Replace("\n", " ");
                    if (t.Length > 0)
                        InsertText(e, t, "insertFromPaste");
                }
                _suppressChars = true;
                return;
        }
    }

    private int CaretFromPointer(Element e)
    {
        var b = e._box;
        if (b == null)
            return 0;
        var (lx, ly) = ToLocal(e, X, Y);
        if (e is HTMLTextAreaElement ta)
            return Paint.Controls.TextAreaIndexAt(ta, b, lx - b.BorderL - b.PadL, ly - b.BorderT - b.PadT);   // [dom-text] wrapped lines
        float x = lx - b.BorderL - b.PadL + (e is HTMLInputElement i ? i._textScroll : 0);
        var v = ValueOf(e);
        if (e is HTMLInputElement { type: "password" })
            v = new string('•', v.Length);
        if (v.Length == 0)
            return 0;
        var font = LayoutEngine.FontFor(b.Style);
        var st = Typography.TextShaper.Shape(v, font, b.Style.LetterSpacing, b.Style.WordSpacing, !b.Style.KerningNone);
        x -= Paint.Controls.AlignOffset(b, st.Width, b.ContentW);   // [dom-fixes] text-align
        for (int k = 0; k < v.Length; k++)
            if (x < (st.X[k] + st.X[k + 1]) / 2)
                return k;
        return v.Length;
    }

    private void SelectWord(Element e, int idx)
    {
        var v = ValueOf(e);
        int a = idx, b = idx;
        while (a > 0 && char.IsLetterOrDigit(v[a - 1]))
            a--;
        while (b < v.Length && char.IsLetterOrDigit(v[b]))
            b++;
        SetSelection(e, a, b);
    }

    private void TextSelectTo(Element e)
    {
        if (!e._connected)
        {
            _textDrag = null;
            return;
        }
        int idx = CaretFromPointer(e);
        SetSelection(e, _textAnchor, idx);
        DOM.OnFormStateChanged(e);
    }

    private static void KeepCaretVisible(HTMLInputElement i)
    {
        var b = i._box;
        if (b == null)
            return;
        float cw = b.ContentW;
        var v = i.type == "password" ? new string('•', i.value.Length) : i.value;
        if (v.Length == 0)
        {
            i._textScroll = 0;
            return;
        }
        var font = LayoutEngine.FontFor(b.Style);
        var st = Typography.TextShaper.Shape(v, font, b.Style.LetterSpacing, b.Style.WordSpacing, !b.Style.KerningNone);
        int caret = Math.Clamp(i._selDir == "backward" ? i._selStart : i._selEnd, 0, v.Length);
        float cx = st.X[caret];
        float total = st.Width;
        float was = i._textScroll;
        if (cx - i._textScroll > cw - 1)
            i._textScroll = cx - cw + 1;
        if (cx - i._textScroll < 0)
            i._textScroll = cx;
        i._textScroll = Math.Clamp(i._textScroll, 0, MathF.Max(0, total - cw + 1));
        // the field was painted with the old offset (a value set by a script after this frame's input pass, a field laid out
        // narrower first): repaint it, or it keeps showing its text shifted (Coinvale's log-in e-mail, first letter cut off)
        if (MathF.Abs(i._textScroll - was) > 0.01f)
            DOM.OnReplacedContentChanged(i, sizeChanged: false);
    }

    // ── range ────────────────────────────────────────────────────────────────────

    private void SetRangeFromPointer(HTMLInputElement r)
    {
        var b = r._box;
        if (b == null)
            return;
        var (lx, _) = ToLocal(r, X, Y);
        float cw = b.ContentW;
        float thumb = 16;
        if (r._st?.Pseudo != null && r._st.Pseudo.TryGetValue("-webkit-slider-thumb", out var tp) && !tp.Width.IsAuto && b.Style.Appearance == Appearance.None)
        {
            thumb = tp.Width.Resolve(cw);
            if (DOM.newerBrowserRules)
            {
                var parts = Paint.SliderParts.Of(b, r, tp);
                lx -= parts.RoomX - parts.TrackX;
                cw = parts.RoomW;
            }
        }
        float x = lx - b.BorderL - b.PadL - thumb / 2;
        float span = MathF.Max(1, cw - thumb);
        double frac = Math.Clamp(x / span, 0, 1);
        SetRangeValue(r, r.MinValue + frac * (r.MaxValue - r.MinValue), commit: false);
    }

    private static void SetRangeValue(HTMLInputElement r, double v, bool commit)
    {
        var before = r.value;
        r.valueAsNumber = r.ClampToRange(v);
        if (r.value == before)
            return;
        Fire(r, new InputEvent("input") { bubbles = true, composed = true, isTrusted = true });
        if (commit)
            Fire(r, new DomEvent("change") { bubbles = true, isTrusted = true });
    }

    // ── select popup ─────────────────────────────────────────────────────────────

    private void OpenPopup(HTMLSelectElement s)
    {
        _popup?.Close();
        _popup = new SelectPopup(s, this);
        if (!_popup.Open)
            _popup = null;
    }

    internal void PopupClosed(SelectPopup p)
    {
        if (ReferenceEquals(_popup, p))
            _popup = null;
    }
    internal static void FireSelectChange(HTMLSelectElement s) => FireInputChange(s);

    // ── cursor ───────────────────────────────────────────────────────────────────

    private string _cursor = "";

    /// <summary>[dom-text] The cursor the page asks for under the pointer (the CSS value, <c>auto</c> resolved: <c>text</c> over
    /// selectable text and text fields, else <c>default</c>; "" over the page surface) — for tests.</summary>
    public string Cursor => _cursor;
    private bool _customCursorPending;
    private static readonly Dictionary<string, (Silk.NET.Core.RawImage raw, int hx, int hy)?> _cursorImages = new();

    /// <summary>[dom-text] The image of a <c>cursor: url(…) x y, fallback</c> value (the first url that loads), as an RGBA cursor.</summary>
    private static (Silk.NET.Core.RawImage raw, int hx, int hy)? CustomCursor(string value)
    {
        if (_cursorImages.TryGetValue(value, out var cached))
            return cached;
        (Silk.NET.Core.RawImage, int, int)? result = null;
        var m = System.Text.RegularExpressions.Regex.Match(value, @"url\(\s*(['""]?)(.*?)\1\s*\)\s*(\d+(?:\.\d+)?)?\s*(\d+(?:\.\d+)?)?", System.Text.RegularExpressions.RegexOptions.Singleline);
        if (m.Success)
        {
            try
            {
                var res = Paint.ImageRegistry.Resolve(m.Groups[2].Value);
                Canvas2D? cv = res.Canvas;
                if (cv == null && res.Svg != null && res.Width > 0 && res.Height > 0)
                {
                    cv = new Canvas2D(Math.Min(128, res.Width), Math.Min(128, res.Height));
                    Paint.SvgRaster.Render(res.Svg, cv, cv.Width, cv.Height, "rgb(0, 0, 0)");
                }
                if (cv != null && cv.Width > 0 && cv.Height > 0)
                {
                    var px = cv.getImageData(0, 0, cv.Width, cv.Height).data;
                    var bytes = new byte[px.Length];
                    for (int i = 0; i < bytes.Length; i++)
                        bytes[i] = (byte)px[i];
                    int hx = m.Groups[3].Success ? (int)double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
                    int hy = m.Groups[4].Success ? (int)double.Parse(m.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
                    result = (new Silk.NET.Core.RawImage(cv.Width, cv.Height, bytes), Math.Clamp(hx, 0, cv.Width - 1), Math.Clamp(hy, 0, cv.Height - 1));
                }
            }
            catch { result = null; }
        }
        _cursorImages[value] = result;
        return result;
    }

    private void UpdateCursor()
    {
        string want = "";
        if (_hover != null && WantsPointer)
        {
            var cs = _hover._st?.Style;
            want = cs?.Cursor ?? "auto";
            // [dom-text] auto: the I-beam over selectable text (Chrome), else the arrow
            if (want == "auto")
                want = IsTextField(_hover) || Layout.TextPositions.OverSelectableText(_hover, X, Y) ? "text" : "default";
        }
        if (want == _cursor && !(want.Contains("url(", StringComparison.Ordinal) && _customCursorPending))
            return;
        _cursor = want;
        try
        {
            var ctx = InputManager.Context;
            if (ctx == null || ctx.Mice.Count == 0 || InputManager.CursorLocked)
                return;
            var cur = ctx.Mice[0].Cursor;
            // [dom-text] cursor: none hides it; url(image) [x y] uses the image (SVG / PNG data or files, hotspot), else its fallback keyword
            if (want.Contains("url(", StringComparison.Ordinal))
            {
                if (CustomCursor(want) is { } img)
                {
                    cur.CursorMode = CursorMode.Normal;
                    cur.Type = CursorType.Custom;
                    cur.HotspotX = img.hx;
                    cur.HotspotY = img.hy;
                    cur.Image = img.raw;
                    _customCursorPending = false;
                    return;
                }
                int c = want.LastIndexOf(',');
                want = c >= 0 ? want[(c + 1)..].Trim() : "default";
            }
            cur.Type = CursorType.Standard;
            cur.CursorMode = want == "none" ? CursorMode.Hidden : CursorMode.Normal;
            cur.StandardCursor = want switch
            {
                "pointer" => StandardCursor.Hand,
                "text" or "vertical-text" => StandardCursor.IBeam,
                "crosshair" or "cell" => StandardCursor.Crosshair,
                "ew-resize" or "col-resize" or "e-resize" or "w-resize" => StandardCursor.HResize,
                "ns-resize" or "row-resize" or "n-resize" or "s-resize" => StandardCursor.VResize,
                "nwse-resize" or "nw-resize" or "se-resize" => StandardCursor.NwseResize,
                "nesw-resize" or "ne-resize" or "sw-resize" => StandardCursor.NeswResize,
                "move" or "all-scroll" => StandardCursor.ResizeAll,
                "grab" or "grabbing" => StandardCursor.Hand,
                "not-allowed" or "no-drop" => StandardCursor.NotAllowed,
                "wait" => StandardCursor.Wait,
                "progress" => StandardCursor.WaitArrow,
                _ => StandardCursor.Default,
            };
        }
        catch { }
    }
}

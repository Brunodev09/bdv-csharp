// BdvEngine.Dom — DOM events.
//
// The DOM's base event type IS three.js's `BdvEngine.Three.Event` (the one JS `Event` concept): a file that imports both
// `BdvEngine.Three` and `BdvEngine.Dom` sees exactly one `Event`. The DOM members of `Event` (preventDefault,
// stopPropagation, currentTarget, defaultPrevented, … and, for convenience, every MouseEvent / KeyboardEvent / WheelEvent /
// DragEvent field) are C# 14 extension members declared below, so an untyped listener `e => e.shiftKey` compiles like
// TypeScript's event-map-typed one. Concrete events are the DOM classes (MouseEvent, PointerEvent, KeyboardEvent …),
// all deriving from DomEvent : Event. `new Event(type)` in TS → `new CustomEvent(type)` (a plain DOM event).
using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>Options of <c>new Event(type, init)</c> / <c>new MouseEvent(type, init)</c> … (anonymous objects work too:
/// <c>new { bubbles = true, clientX = 10 }</c>).</summary>
public class EventInit
{
    public bool bubbles, cancelable, composed;
    public object? detail;
}

/// <summary>Base of every event the DOM creates and dispatches (DOM <c>Event</c> state: phases, propagation flags,
/// default action).</summary>
public class DomEvent : Event
{
    public bool bubbles, cancelable, composed;
    public bool isTrusted;
    /// <summary>Milliseconds since startup (DOMHighResTimeStamp).</summary>
    public double timeStamp;
    internal EventTarget? _currentTarget;
    internal int _phase;
    internal bool _stop, _stopImmediate, _canceled, _inPassive, _dispatching;
    internal List<EventTarget>? _path;

    public const int NONE = 0, CAPTURING_PHASE = 1, AT_TARGET = 2, BUBBLING_PHASE = 3;

    public DomEvent(string type) : base(type) { timeStamp = DomTime.Now; }
    public DomEvent(string type, object? init) : this(type) { EventInitReader.Apply(this, init); }

    public EventTarget? currentTarget => _currentTarget;
    public int eventPhase => _phase;
    public bool defaultPrevented => _canceled;
    /// <summary>Legacy alias of <see cref="defaultPrevented"/> (inverted) — <c>returnValue = false</c> cancels.</summary>
    public bool returnValue
    {
        get => !_canceled; set
        {
            if (!value)
                preventDefault();
        }
    }
    public bool cancelBubble
    {
        get => _stop; set
        {
            if (value)
                _stop = true;
        }
    }
    public EventTarget? srcElement => target as EventTarget;

    public void preventDefault()
    {
        if (cancelable && !_inPassive)
            _canceled = true;
    }
    public void stopPropagation() => _stop = true;
    public void stopImmediatePropagation()
    {
        _stop = true;
        _stopImmediate = true;
    }
    /// <summary>The propagation path of the event being dispatched (target first, window last).</summary>
    public List<EventTarget> composedPath() => _path != null ? new List<EventTarget>(_path) : new List<EventTarget>();
}

/// <summary>DOM <c>ErrorEvent</c>: an uncaught exception reported to its global / worker (<c>worker.onerror</c>,
/// <c>window 'error'</c>). Cancelable: <c>preventDefault()</c> stops the default report (the console's "Uncaught …").</summary>
public class ErrorEvent : DomEvent
{
    public string message = "", filename = "";
    public double lineno, colno;
    public object? error;
    public ErrorEvent(string type) : base(type) { cancelable = true; }
    public ErrorEvent(string type, object? init) : base(type, init)
    {
        message = EventInitReader.Get(init, "message") as string ?? "";
        filename = EventInitReader.Get(init, "filename") as string ?? "";
        lineno = EventInitReader.Get(init, "lineno") is double l ? l : 0;
        colno = EventInitReader.Get(init, "colno") is double c ? c : 0;
        error = EventInitReader.Get(init, "error");
    }
    /// <summary>The event for an exception <paramref name="e"/> thrown by script (message "Uncaught Name: text", like Chrome).</summary>
    public static ErrorEvent From(Exception e, string type = "error")
    {
        var v = BdvEngine.Js.JsError.ToJsValue(e);
        string text = v is BdvEngine.Js.JsError je ? $"{je.name}: {je.message}" : BdvEngine.Js.Js.ToStr(v);
        return new ErrorEvent(type) { message = "Uncaught " + text, error = v, isTrusted = true };
    }
}

/// <summary>DOM <c>CustomEvent</c> — and the type to use for TS <c>new Event('x')</c>.</summary>
public class CustomEvent : DomEvent
{
    public object? detail;
    public CustomEvent(string type) : base(type) { }
    public CustomEvent(string type, object? init) : base(type, init) { if (init is EventInit ei) detail = ei.detail; else detail = EventInitReader.Get(init, "detail"); }
}

/// <summary>DOM <c>UIEvent</c>: <c>detail</c> (click count) and <c>view</c>. Modifier keys live here too (DOM puts them on
/// MouseEvent and KeyboardEvent; one place keeps the Event extension members simple).</summary>
public class UIEvent : DomEvent
{
    public int detail;
    public Window? view => DOM.window;
    public bool altKey, ctrlKey, metaKey, shiftKey;
    public UIEvent(string type) : base(type) { }
    public UIEvent(string type, object? init) : base(type, init) { }
    public bool getModifierState(string key) => key switch
    {
        "Alt" => altKey,
        "Control" => ctrlKey,
        "Meta" => metaKey,
        "Shift" => shiftKey,
        _ => false,
    };
}

public class MouseEvent : UIEvent
{
    public double clientX, clientY, screenX, screenY, pageX, pageY, offsetX, offsetY, movementX, movementY;
    /// <summary>Button that changed: 0 main (left), 1 auxiliary (middle), 2 secondary (right).</summary>
    public int button;
    /// <summary>Buttons held: 1 left, 2 right, 4 middle.</summary>
    public int buttons;
    public EventTarget? relatedTarget;
    public double x => clientX;
    public double y => clientY;
    public MouseEvent(string type) : base(type) { }
    public MouseEvent(string type, object? init) : base(type, init) { }
}

public class PointerEvent : MouseEvent
{
    public int pointerId = 1;
    public string pointerType = "mouse";
    public bool isPrimary = true;
    public double pressure, width = 1, height = 1, tiltX, tiltY, twist, tangentialPressure;
    public PointerEvent(string type) : base(type) { }
    public PointerEvent(string type, object? init) : base(type, init) { }
    public List<PointerEvent> getCoalescedEvents() => new() { this };
    public List<PointerEvent> getPredictedEvents() => new();
}

public class WheelEvent : MouseEvent
{
    public double deltaX, deltaY, deltaZ;
    /// <summary>0 = pixels (what Chrome reports for mouse wheels), 1 = lines, 2 = pages.</summary>
    public int deltaMode;
    public const int DOM_DELTA_PIXEL = 0, DOM_DELTA_LINE = 1, DOM_DELTA_PAGE = 2;
    public WheelEvent(string type) : base(type) { }
    public WheelEvent(string type, object? init) : base(type, init) { }
}

public class DragEvent : MouseEvent
{
    public DataTransfer? dataTransfer;
    public DragEvent(string type) : base(type) { }
    public DragEvent(string type, object? init) : base(type, init) { }
}

public class KeyboardEvent : UIEvent
{
    /// <summary>The key's value with the current modifiers / layout (<c>"a"</c>, <c>"A"</c>, <c>"Enter"</c>, <c>" "</c>).</summary>
    public string key = "";
    /// <summary>The physical key (<c>"KeyA"</c>, <c>"Digit1"</c>, <c>"Space"</c>, <c>"Escape"</c>, <c>"ArrowUp"</c>).</summary>
    public string code = "";
    public bool repeat, isComposing;
    public int location;
    /// <summary>Legacy key code (<c>e.keyCode</c> / <c>e.which</c>).</summary>
    public int keyCode, charCode;
    public int which => keyCode;
    public KeyboardEvent(string type) : base(type) { }
    public KeyboardEvent(string type, object? init) : base(type, init) { }
}

public class FocusEvent : UIEvent
{
    public EventTarget? relatedTarget;
    public FocusEvent(string type) : base(type) { }
    public FocusEvent(string type, object? init) : base(type, init) { }
}

public class InputEvent : UIEvent
{
    public new string? data;
    public string inputType = "insertText";
    public bool isComposingInput;
    public InputEvent(string type) : base(type) { }
    public InputEvent(string type, object? init) : base(type, init) { }
}

/// <summary>HTML5 drag-and-drop payload (<c>e.dataTransfer</c>).</summary>
public class DataTransfer
{
    private readonly List<(string type, string data)> _items = new();
    public string dropEffect = "none";
    public string effectAllowed = "all";
    public List<string> types
    {
        get
        {
            var l = new List<string>();
            foreach (var (t, _) in _items)
                l.Add(t);
            return l;
        }
    }
    public List<object> files { get; } = new();
    public void setData(string format, string data)
    {
        format = Normalize(format);
        for (int i = 0; i < _items.Count; i++)
        if (_items[i].type == format)
        {
            _items[i] = (format, data);
            return;
        }
        _items.Add((format, data));
    }
    public string getData(string format)
    {
        format = Normalize(format);
        foreach (var (t, d) in _items)
        if (t == format)
            return d;
        return "";
    }
    public void clearData(string? format = null)
    {
        if (format == null)
            _items.Clear();
        else
            _items.RemoveAll(i => i.type == Normalize(format));
    }
    /// <summary>Custom drag image (the element is painted under the pointer, offset by (x, y)).</summary>
    public void setDragImage(Element image, double x, double y)
    {
        DragImage = image;
        DragImageX = x;
        DragImageY = y;
    }
    internal Element? DragImage;
    internal double DragImageX, DragImageY;
    private static string Normalize(string f)
    {
        f = f.ToLowerInvariant();
        return f == "text" ? "text/plain" : f == "url" ? "text/uri-list" : f;
    }
}

/// <summary>The DOM members of <see cref="Event"/> (three.js's Event is the JS Event: this makes it the DOM one).</summary>
public static class DomEventMembers
{
    extension(Event e)
    {
        // ── Event ──
        public bool bubbles => (e as DomEvent)?.bubbles ?? false;
        public bool cancelable => (e as DomEvent)?.cancelable ?? false;
        public bool composed => (e as DomEvent)?.composed ?? false;
        public bool isTrusted => (e as DomEvent)?.isTrusted ?? false;
        public double timeStamp => (e as DomEvent)?.timeStamp ?? 0;
        public EventTarget? currentTarget => (e as DomEvent)?._currentTarget;
        public int eventPhase => (e as DomEvent)?._phase ?? 0;
        public bool defaultPrevented => (e as DomEvent)?._canceled ?? false;
        public EventTarget? srcElement => e.target as EventTarget;
        public void preventDefault() => (e as DomEvent)?.preventDefault();
        public void stopPropagation()
        {
            if (e is DomEvent d)
                d._stop = true;
        }
        public void stopImmediatePropagation()
        {
            if (e is DomEvent d)
            {
                d._stop = true;
                d._stopImmediate = true;
            }
        }
        public List<EventTarget> composedPath() => (e as DomEvent)?.composedPath() ?? new List<EventTarget>();

        // ── UIEvent / modifiers ──
        public int detail => e is UIEvent u ? u.detail : 0;
        public bool altKey => (e as UIEvent)?.altKey ?? false;
        public bool ctrlKey => (e as UIEvent)?.ctrlKey ?? false;
        public bool metaKey => (e as UIEvent)?.metaKey ?? false;
        public bool shiftKey => (e as UIEvent)?.shiftKey ?? false;
        public bool getModifierState(string key) => (e as UIEvent)?.getModifierState(key) ?? false;

        // ── MouseEvent / PointerEvent ──
        public double clientX => (e as MouseEvent)?.clientX ?? 0;
        public double clientY => (e as MouseEvent)?.clientY ?? 0;
        public double pageX => (e as MouseEvent)?.pageX ?? 0;
        public double pageY => (e as MouseEvent)?.pageY ?? 0;
        public double screenX => (e as MouseEvent)?.screenX ?? 0;
        public double screenY => (e as MouseEvent)?.screenY ?? 0;
        public double offsetX => (e as MouseEvent)?.offsetX ?? 0;
        public double offsetY => (e as MouseEvent)?.offsetY ?? 0;
        public double movementX => (e as MouseEvent)?.movementX ?? 0;
        public double movementY => (e as MouseEvent)?.movementY ?? 0;
        public int button => (e as MouseEvent)?.button ?? 0;
        public int buttons => (e as MouseEvent)?.buttons ?? 0;
        public EventTarget? relatedTarget => e is MouseEvent m ? m.relatedTarget : (e as FocusEvent)?.relatedTarget;
        public int pointerId => (e as PointerEvent)?.pointerId ?? 0;
        public string pointerType => (e as PointerEvent)?.pointerType ?? "";
        public bool isPrimary => (e as PointerEvent)?.isPrimary ?? false;

        // ── WheelEvent ──
        public double deltaX => (e as WheelEvent)?.deltaX ?? 0;
        public double deltaY => (e as WheelEvent)?.deltaY ?? 0;
        public double deltaZ => (e as WheelEvent)?.deltaZ ?? 0;
        public int deltaMode => (e as WheelEvent)?.deltaMode ?? 0;

        // ── KeyboardEvent ──
        public string key => (e as KeyboardEvent)?.key ?? "";
        public string code => (e as KeyboardEvent)?.code ?? "";
        public bool repeat => (e as KeyboardEvent)?.repeat ?? false;
        public int keyCode => (e as KeyboardEvent)?.keyCode ?? 0;
        public int which => (e as KeyboardEvent)?.keyCode ?? 0;

        // ── DragEvent / InputEvent ──
        public DataTransfer? dataTransfer => (e as DragEvent)?.dataTransfer;
        public string? data => (e as InputEvent)?.data;
        public string inputType => (e as InputEvent)?.inputType ?? "";
    }
}

/// <summary>Reads <c>init</c> dictionaries (EventInit subclasses, anonymous objects, dictionaries) into event fields.</summary>
internal static class EventInitReader
{
    private static readonly Dictionary<Type, System.Reflection.MemberInfo[]> _members = new();

    internal static object? Get(object? init, string name)
    {
        if (init == null)
            return null;
        if (init is IDictionary<string, object?> d)
            return d.TryGetValue(name, out var v) ? v : null;
        // tsnet objects (generated literal classes, JsObject): their own JS properties
        if (init is BdvEngine.Js.IJsObject jo && jo.__tryGet(name, out var jv))
            return jv;
        foreach (var m in Members(init.GetType()))
            if (m.Name == name)
                return m is System.Reflection.PropertyInfo p ? p.GetValue(init) : ((System.Reflection.FieldInfo)m).GetValue(init);
        return null;
    }

    private static System.Reflection.MemberInfo[] Members(Type t)
    {
        lock (_members)
        {
            if (_members.TryGetValue(t, out var ms))
                return ms;
            var list = new List<System.Reflection.MemberInfo>();
            foreach (var p in t.GetProperties())
            if (p.CanRead && p.GetIndexParameters().Length == 0)
                list.Add(p);
            foreach (var f in t.GetFields())
                list.Add(f);
            return _members[t] = list.ToArray();
        }
    }

    /// <summary>Copy matching init members onto the event's public fields (bubbles, clientX, key, …).</summary>
    internal static void Apply(DomEvent ev, object? init)
    {
        if (init == null)
            return;
        var et = ev.GetType();
        IEnumerable<(string, object?)> pairs;
        if (init is IDictionary<string, object?> d)
            pairs = d.Select(kv => (kv.Key, kv.Value));
        else
            pairs = Members(init.GetType()).Select(m => (m.Name, m is System.Reflection.PropertyInfo p ? p.GetValue(init) : ((System.Reflection.FieldInfo)m).GetValue(init)));
        foreach (var (name, value) in pairs)
        {
            if (value == null || name == "type")
                continue;
            var f = et.GetField(name);
            if (f == null || f.IsInitOnly)
                continue;
            try
            {
                object v = value;
                if (f.FieldType == typeof(double) && value is IConvertible)
                    v = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
                else if (f.FieldType == typeof(int) && value is IConvertible)
                    v = Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
                if (f.FieldType.IsInstanceOfType(v))
                    f.SetValue(ev, v);
            }
            catch { /* ignore mismatched init members, like the browser */ }
        }
    }
}

/// <summary>Milliseconds since startup (same clock as three's <c>performance.now()</c>).</summary>
internal static class DomTime
{
    public static double Now => BdvEngine.Three.THREE.performance.now();
}

using Event = BdvEngine.Three.Event;

namespace BdvEngine.Dom;

/// <summary>Options of <c>addEventListener</c> (anonymous objects work too: <c>new { passive = true, capture = true }</c>,
/// or just <c>true</c> for capture).</summary>
public class AddEventListenerOptions : EventListenerOptions
{
    public bool once, passive;
}

/// <summary>DOM <c>EventTarget</c>: listeners with capture / bubble phases, <c>once</c>, <c>passive</c>, and
/// <c>dispatchEvent</c>.</summary>
public class EventTarget
{
    internal sealed class Listener
    {
        public string Type = "";
        public object Key = null!;          // the delegate the caller passed (what removeEventListener matches)
        public Action<Event> Invoke = null!;
        public bool Capture, Once, Passive, Removed;
    }

    internal List<Listener>? _listeners;

    // ── addEventListener ─────────────────────────────────────────────────────────

    /// <summary><c>el.addEventListener('click', e => { … })</c>. <paramref name="options"/>: <c>true</c> (capture),
    /// <see cref="AddEventListenerOptions"/> or an anonymous <c>new { capture, once, passive }</c>.</summary>
    public void addEventListener(string type, Action<Event> listener, object? options = null)
        => Add(type, listener, listener, options);

    /// <summary>Typed listener: <c>el.addEventListener("keydown", (KeyboardEvent e) => …)</c>.</summary>
    public void addEventListener<T>(string type, Action<T> listener, object? options = null) where T : Event
        => Add(type, listener, e => { if (e is T t) listener(t); }, options);

    /// <summary>Listener without the event argument (<c>window.addEventListener('resize', applyScale)</c>).</summary>
    public void addEventListener(string type, Action listener, object? options = null)
        => Add(type, listener, _ => listener(), options);

    /// <summary>Any other delegate (a method group like <c>onKeyDown(KeyboardEvent e)</c>, or a <c>Delegate</c> variable).</summary>
    public void addEventListener(string type, Delegate listener, object? options = null)
    {
        switch (listener)
        {
            case null:
                return;
            case Action<Event> a:
                Add(type, a, a, options);
                break;
            case Action a0:
                Add(type, a0, _ => a0(), options);
                break;
            default:
                var ps = listener.Method.GetParameters();
                var pt = ps.Length == 1 ? ps[0].ParameterType : null;
                Add(type, listener, e =>
                {
                    if (pt == null)
                        listener.DynamicInvoke(Array.Empty<object?>());
                    else if (pt.IsInstanceOfType(e))
                        listener.DynamicInvoke(e);
                }, options);
                break;
        }
    }

    public void removeEventListener(string type, Action<Event> listener, object? options = null) => Remove(type, listener, options);
    public void removeEventListener(string type, Delegate listener, object? options = null) => Remove(type, listener, options);
    public void removeEventListener<T>(string type, Action<T> listener, object? options = null) where T : Event => Remove(type, listener, options);
    public void removeEventListener(string type, Action listener, object? options = null) => Remove(type, listener, options);

    internal virtual void Add(string type, object key, Action<Event> invoke, object? options)
    {
        if (key == null)
            return;
        ReadOptions(options, out bool capture, out bool once, out bool passive);
        _listeners ??= new List<Listener>(2);
        foreach (var l in _listeners)
            if (!l.Removed && l.Type == type && l.Capture == capture && Equals(l.Key, key))
                return;   // duplicates are ignored
        _listeners.Add(new Listener { Type = type, Key = key, Invoke = invoke, Capture = capture, Once = once, Passive = passive });
        OnListenersChanged(type);
    }

    internal void Remove(string type, object key, object? options)
    {
        if (_listeners == null || key == null)
            return;
        ReadOptions(options, out bool capture, out _, out _);
        for (int i = 0; i < _listeners.Count; i++)
        {
            var l = _listeners[i];
            if (l.Type == type && l.Capture == capture && Equals(l.Key, key))
            {
                l.Removed = true;
                _listeners.RemoveAt(i);
                OnListenersChanged(type);
                return;
            }
        }
    }

    internal virtual void OnListenersChanged(string type)
    {
    }

    internal bool HasListeners(string type)
    {
        if (_listeners == null)
            return false;
        foreach (var l in _listeners)
        if (l.Type == type)
            return true;
        return false;
    }

    internal static void ReadOptions(object? options, out bool capture, out bool once, out bool passive)
    {
        capture = once = passive = false;
        switch (options)
        {
            case null:
                return;
            case bool b:
                capture = b;
                return;
            case AddEventListenerOptions o:
                capture = o.capture;
                once = o.once;
                passive = o.passive;
                return;
            case EventListenerOptions eo:
                capture = eo.capture;
                return;
            default:
                capture = EventInitReader.Get(options, "capture") is true;
                once = EventInitReader.Get(options, "once") is true;
                passive = EventInitReader.Get(options, "passive") is true;
                return;
        }
    }

    // ── on<event> handler properties ─────────────────────────────────────────────

    private Dictionary<string, (Delegate fn, Action<Event> invoke)>? _handlers;

    internal void SetHandler(string type, Delegate? fn)
    {
        _handlers ??= new();
        if (_handlers.TryGetValue(type, out var old))
        {
            Remove(type, old.invoke, null);
            _handlers.Remove(type);
        }
        if (fn == null)
            return;
        Action<Event> inv = fn switch
        {
            Action<Event> a => a,
            Action a0 => _ => a0(),
            _ => e => fn.DynamicInvoke(fn.Method.GetParameters().Length == 0 ? Array.Empty<object?>() : new object?[] { e }),
        };
        _handlers[type] = (fn, inv);
        Add(type, inv, inv, null);
    }

    internal Delegate? GetHandler(string type) => _handlers != null && _handlers.TryGetValue(type, out var h) ? h.fn : null;

    // ── dispatch ──────────────────────────────────────────────────────────────────

    /// <summary>The next target up the propagation path (a node's parent, the document's window).</summary>
    internal virtual EventTarget? GetParentForEvent(Event e) => null;

    /// <summary>Dispatch <paramref name="e"/> at this target (capture → target → bubble). Returns false when a
    /// listener called <c>preventDefault()</c> on a cancelable event.</summary>
    public bool dispatchEvent(Event e)
    {
        var de = e as DomEvent;
        if (de == null)
        {
            // a plain three.js Event (TS `new Event('x')` ported literally): deliver it to this target's listeners only
            e.target = this;
            Invoke(this, e, null, capturePhase: true, atTarget: true);
            return true;
        }
        if (de._dispatching)
            throw new InvalidOperationException("InvalidStateError: the event is already being dispatched");
        de._dispatching = true;
        de.target = this;
        de._stop = de._stopImmediate = false;
        var path = de._path ??= new List<EventTarget>(16);
        path.Clear();
        for (EventTarget? t = this; t != null; t = t.GetParentForEvent(e))
            path.Add(t);
        try
        {
            // capture: from the top down to the target's parent
            for (int i = path.Count - 1; i >= 1 && !de._stop; i--)
            {
                de._phase = DomEvent.CAPTURING_PHASE;
                Invoke(path[i], e, de, capturePhase: true, atTarget: false);
            }
            // at target: capture listeners first, then the others (current DOM spec order)
            if (!de._stop)
            {
                de._phase = DomEvent.AT_TARGET;
                Invoke(this, e, de, capturePhase: true, atTarget: false);
                if (!de._stopImmediate)
                    Invoke(this, e, de, capturePhase: false, atTarget: false);
            }
            // bubble
            if (de.bubbles)
                for (int i = 1; i < path.Count && !de._stop; i++)
                {
                    de._phase = DomEvent.BUBBLING_PHASE;
                    Invoke(path[i], e, de, capturePhase: false, atTarget: false);
                }
        }
        finally
        {
            de._phase = DomEvent.NONE;
            de._currentTarget = null;
            de._dispatching = false;
        }
        return !de._canceled;
    }

    private static readonly List<Listener> _scratch = new();

    private static void Invoke(EventTarget t, Event e, DomEvent? de, bool capturePhase, bool atTarget)
    {
        var ls = t._listeners;
        if (ls == null || ls.Count == 0)
            return;
        // snapshot: listeners added during dispatch don't run, removed ones don't either
        Listener[] snap;
        lock (_scratch)
        {
            _scratch.Clear();
            foreach (var l in ls)
                if (l.Type == e.type && (atTarget || l.Capture == capturePhase))
                    _scratch.Add(l);
            if (_scratch.Count == 0)
                return;
            snap = _scratch.ToArray();
        }
        if (de != null)
            de._currentTarget = t;
        foreach (var l in snap)
        {
            if (l.Removed)
                continue;
            if (l.Once)
                t.Remove(l.Type, l.Key, l.Capture);
            if (de != null)
                de._inPassive = l.Passive;
            // [dom-text] a listener of an event the browser dispatched, called with an empty script stack, is followed by a
            // microtask checkpoint (HTML "clean up after running script"): a second listener sees the first one's promise reactions /
            // queued microtasks done; listeners of events script dispatches (el.click(), dispatchEvent) run back to back like Chrome's
            bool checkpoint = DOM.ScriptDepth == 0 && de is { isTrusted: true };
            DOM.ScriptDepth++;
            try
            {
                l.Invoke(e);
            }
            catch (Exception ex) { ListenerErrors.Note(); DOM.ReportListenerError(e.type, ex); }
            finally { DOM.ScriptDepth--; }
            if (checkpoint)
                DOM.MicrotaskCheckpoint();
            if (de != null)
            {
                de._inPassive = false;
                if (de._stopImmediate)
                    break;
            }
        }
    }
}

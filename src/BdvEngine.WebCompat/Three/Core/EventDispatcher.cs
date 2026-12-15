namespace BdvEngine.Three;

/// <summary>three.js event object (<c>{ type: 'change' }</c>). Common payload fields are typed; anything else goes
/// in <see cref="data"/>.</summary>
public class Event
{
    public string type;
    public object? target;
    public Object3D? child;
    public AnimationAction? action;
    public double direction, loopDelta;
    public Dictionary<string, object?>? data;
    public Event(string type) => this.type = type;
}

/// <summary>three.js <c>EventDispatcher</c>.</summary>
public class EventDispatcher
{
    private Dictionary<string, List<Action<Event>>>? _listeners;

    public void addEventListener(string type, Action<Event> listener)
    {
        _listeners ??= new();
        if (!_listeners.TryGetValue(type, out var list))
            _listeners[type] = list = new();
        if (!list.Contains(listener))
            list.Add(listener);
    }
    /// <summary>Listener without the event argument (<c>controls.addEventListener('change', render)</c>).</summary>
    public void addEventListener(string type, Action listener) => addEventListener(type, WrapCache(listener));
    public bool hasEventListener(string type, Action<Event> listener) => _listeners != null && _listeners.TryGetValue(type, out var l) && l.Contains(listener);
    public void removeEventListener(string type, Action<Event> listener)
    {
        if (_listeners != null && _listeners.TryGetValue(type, out var l))
            l.Remove(listener);
    }
    public void removeEventListener(string type, Action listener)
    {
        if (_wrapped != null && _wrapped.TryGetValue(listener, out var w))
            removeEventListener(type, w);
    }
    public void dispatchEvent(Event e)
    {
        if (_listeners == null || !_listeners.TryGetValue(e.type, out var list) || list.Count == 0)
            return;
        e.target = this;
        var array = list.ToArray();
        foreach (var f in array)
            f(e);
        e.target = null;
    }
    public void dispatchEvent(string type) => dispatchEvent(new Event(type));

    private Dictionary<Action, Action<Event>>? _wrapped;
    private Action<Event> WrapCache(Action a)
    {
        _wrapped ??= new();
        if (!_wrapped.TryGetValue(a, out var w))
            _wrapped[a] = w = _ => a();
        return w;
    }
}

/// <summary>three.js <c>Layers</c> (32 bit mask; the renderer draws an object when it shares a layer with the camera).</summary>
public class Layers
{
    public uint mask = 1;
    public void set(int layer) => mask = 1u << layer;
    public void enable(int layer) => mask |= 1u << layer;
    public void enableAll() => mask = 0xffffffff;
    public void toggle(int layer) => mask ^= 1u << layer;
    public void disable(int layer) => mask &= ~(1u << layer);
    public void disableAll() => mask = 0;
    public bool test(Layers layers) => (mask & layers.mask) != 0;
    public bool isEnabled(int layer) => (mask & (1u << layer)) != 0;
}

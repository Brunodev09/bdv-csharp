namespace BdvEngine;

/// <summary>
/// A scene's <c>Events</c>: named, typed events carried by the engine's <see cref="MessageBus"/>, so every scene,
/// behaviour and engine module that uses the bus hears them (and the scene hears theirs).
/// <code>
/// Events.On&lt;DebrisHit&gt;("debris:hit", hit => Sound.Play("smash"));
/// Events.Emit("debris:hit", new DebrisHit(position));
/// Events.Once("boss:dead", () => Scenes.Start&lt;VictoryScene&gt;());
/// </code>
/// <see cref="Emit{T}(string, T)"/> delivers at once; <see cref="Post{T}"/> queues on the bus (delivered over the next
/// frames, ten a frame). A listener's code runs as its scene's (a <c>Scenes.Start</c> in it stops that scene). When
/// the scene stops, its listeners go with it.
/// </summary>
public sealed class SceneEvents
{
    // Listeners leave the bus only between frames: the bus walks its list while it delivers, so a listener that
    // removes itself (Once, Off, its scene stopping) is switched off at once and taken off the bus later.
    private static readonly List<Listener> Finished = new();

    private readonly GameScene _scene;
    private readonly List<Listener> _listeners = new();

    internal SceneEvents(GameScene scene) => _scene = scene;

    /// <summary>Call <paramref name="handler"/> with the payload of every <paramref name="name"/> event whose payload
    /// is a <typeparamref name="T"/>.</summary>
    public void On<T>(string name, Action<T> handler) => Listen(name, handler, once: false);

    /// <summary>Call <paramref name="handler"/> on every <paramref name="name"/> event.</summary>
    public void On(string name, Action handler) => Listen(name, handler, once: false);

    /// <summary>Call <paramref name="handler"/> on every event whose payload is a <typeparamref name="T"/> sent with
    /// <see cref="Emit{T}(T)"/> (the event is named after the type).</summary>
    public void On<T>(Action<T> handler) => Listen(NameOf<T>(), handler, once: false);

    /// <summary>As <see cref="On{T}(string, Action{T})"/>, for the next such event only.</summary>
    public void Once<T>(string name, Action<T> handler) => Listen(name, handler, once: true);

    /// <summary>As <see cref="On(string, Action)"/>, for the next such event only.</summary>
    public void Once(string name, Action handler) => Listen(name, handler, once: true);

    /// <summary>Stop calling <paramref name="handler"/> for <paramref name="name"/>.</summary>
    public void Off(string name, Delegate handler)
    {
        for (int i = _listeners.Count - 1; i >= 0; i--)
        {
            var listener = _listeners[i];
            if (listener.Name == name && listener.Handler.Equals(handler))
                Finish(i);
        }
    }

    /// <summary>Stop every listener of this scene for <paramref name="name"/>.</summary>
    public void Off(string name)
    {
        for (int i = _listeners.Count - 1; i >= 0; i--)
        {
            if (_listeners[i].Name == name)
                Finish(i);
        }
    }

    /// <summary>Send <paramref name="name"/> with <paramref name="payload"/> to every listener now.</summary>
    public void Emit<T>(string name, T payload)
        => MessageBus.Emit(new Message(name, _scene, payload, MessagePriority.Critical));

    /// <summary>Send <paramref name="name"/> (no payload) to every listener now.</summary>
    public void Emit(string name) => MessageBus.Emit(new Message(name, _scene, null, MessagePriority.Critical));

    /// <summary>Send <paramref name="payload"/> to the <see cref="On{T}(Action{T})"/> listeners of its type
    /// now.</summary>
    public void Emit<T>(T payload) => Emit(NameOf<T>(), payload);

    /// <summary>Queue <paramref name="name"/> with <paramref name="payload"/> on the bus (delivered over the next
    /// frames).</summary>
    public void Post<T>(string name, T payload)
        => MessageBus.Emit(new Message(name, _scene, payload, MessagePriority.Default));

    /// <summary>How many listeners this scene has.</summary>
    public int Count => _listeners.Count;

    /// <summary>What this scene listens to: the event, the code it calls and whether that is only for the next one
    /// (what the editor lists).</summary>
    internal IEnumerable<(string Name, Delegate Handler, bool Once)> Listeners
        => _listeners.Select(listener => (listener.Name, listener.Handler, listener.Once));

    /// <summary>The scene stopped: all its listeners go.</summary>
    internal void RemoveAll()
    {
        for (int i = _listeners.Count - 1; i >= 0; i--)
            Finish(i);
    }

    /// <summary>Take finished listeners off the bus (the scene manager calls this before a frame's scenes
    /// run).</summary>
    internal static void RemoveFinishedListeners()
    {
        if (Finished.Count == 0)
            return;
        foreach (var listener in Finished)
            MessageBus.Unsubscribe(listener.Name, listener);
        Finished.Clear();
    }

    private void Listen<T>(string name, Action<T> handler, bool once)
        => Subscribe(new Listener(this, name, handler, once, payload => payload is T, payload => handler((T)payload!)));

    private void Listen(string name, Action handler, bool once)
        => Subscribe(new Listener(this, name, handler, once, _ => true, _ => handler()));

    private void Subscribe(Listener listener)
    {
        _listeners.Add(listener);
        MessageBus.Subscribe(listener.Name, listener);
    }

    private void Finish(int index)
    {
        var listener = _listeners[index];
        listener.Alive = false;
        _listeners.RemoveAt(index);
        Finished.Add(listener);
    }

    private void Finish(Listener listener)
    {
        int index = _listeners.IndexOf(listener);
        if (index >= 0)
            Finish(index);
    }

    private static string NameOf<T>() => typeof(T).FullName ?? typeof(T).Name;

    private sealed class Listener : IMessageHandler
    {
        private readonly SceneEvents _owner;
        private readonly Func<object?, bool> _accepts;
        private readonly Action<object?> _invoke;

        public Listener(SceneEvents owner, string name, Delegate handler, bool once, Func<object?, bool> accepts,
            Action<object?> invoke)
        {
            _owner = owner;
            Name = name;
            Handler = handler;
            Once = once;
            _accepts = accepts;
            _invoke = invoke;
        }

        public string Name
        {
            get;
        }

        public Delegate Handler
        {
            get;
        }

        public bool Once
        {
            get;
        }

        public bool Alive { get; set; } = true;

        public void OnMessage(Message message)
        {
            if (!Alive || !_accepts(message.Context))
                return;
            if (Once)
                _owner.Finish(this);
            var scene = _owner._scene;
            var previous = scene.Manager.EnterCallback(scene);
            try
            {
                _invoke(message.Context);
            }
            finally
            {
                scene.Manager.ExitCallback(previous);
            }
        }
    }
}

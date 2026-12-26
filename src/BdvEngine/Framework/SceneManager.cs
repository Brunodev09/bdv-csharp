namespace BdvEngine;

/// <summary>
/// Runs a game's <see cref="GameScene"/>s: one or several at once, stacked bottom to top (the world scene, a HUD over
/// it, a modal over both).
/// <list type="bullet">
/// <item><see cref="Start{TScene}"/>: stop the calling scene (from outside a scene: every scene) and start this
/// one.</item>
/// <item><see cref="Launch{TScene}"/>: start this one on top, in parallel (a HUD, a pause menu, a map).</item>
/// <item><see cref="Stop{TScene}"/>, <see cref="Pause{TScene}"/>, <see cref="Resume{TScene}"/>.</item>
/// <item><see cref="Switch{TScene}"/>: put the calling scene to sleep (hidden, frozen, state kept) and wake or start
/// this one (road ↔ combat).</item>
/// <item><see cref="Sleep{TScene}"/> / <see cref="Wake{TScene}"/>: the two halves of a switch.</item>
/// </list>
/// Scenes draw bottom to top; UI and pointer input reach them top to bottom, so a modal takes a click before the game
/// behind it sees it. A change asked for during a scene's callback happens right after that callback returns.
/// Inside a scene use <see cref="GameScene.Scenes"/> (a <see cref="SceneControl"/>): its calls act for that scene
/// wherever its code runs. Here "the calling scene" is the scene whose callback is running, if any.
/// </summary>
public sealed partial class SceneManager
{
    private readonly World _world;
    private readonly Dictionary<Type, GameScene> _byType = new();
    private readonly Dictionary<string, GameScene> _byKey = new(StringComparer.Ordinal);
    private readonly List<GameScene> _running = new();
    private readonly List<Action> _queued = new();
    private int _callbackDepth;
    private GameScene? _calling;

    /// <summary>A manager for the scenes of <paramref name="world"/> (<see cref="BdvGame.Run"/> makes the
    /// game's).</summary>
    public SceneManager(World world) => _world = world;

    /// <summary>The running scenes (active, paused or asleep), bottom to top.</summary>
    public IReadOnlyList<GameScene> Running => _running;

    /// <summary>The viewport the scenes draw into, in logical pixels.</summary>
    public int ViewportWidth
    {
        get; private set;
    }

    /// <summary>The viewport the scenes draw into, in logical pixels.</summary>
    public int ViewportHeight
    {
        get; private set;
    }

    // ── registration ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Register a scene type (made with its parameterless constructor) under <paramref name="key"/> or its
    /// class name. Starting a scene by type registers it on first use, so this is only needed to start it by
    /// key.</summary>
    public TScene Register<TScene>(string? key = null)
        where TScene : GameScene
        => (TScene)Register(typeof(TScene), key);

    /// <summary>Register a scene type (made with its parameterless constructor); see
    /// <see cref="Register{TScene}"/>.</summary>
    public GameScene Register(Type sceneType, string? key = null)
    {
        if (_byType.TryGetValue(sceneType, out var known))
            return known;
        if (!typeof(GameScene).IsAssignableFrom(sceneType))
            throw new ArgumentException($"{sceneType.Name} is not a GameScene.");
        var scene = (GameScene)(Activator.CreateInstance(sceneType)
            ?? throw new ArgumentException($"{sceneType.Name} has no parameterless constructor."));
        return Register(scene, key);
    }

    /// <summary>Register a scene you made yourself (one that needs constructor arguments).</summary>
    public GameScene Register(GameScene scene, string? key = null)
    {
        scene.SceneKey = key ?? scene.GetType().Name;
        if (_byKey.TryGetValue(scene.SceneKey, out var other) && other != scene)
        {
            string taken = $"A scene is already registered as \"{scene.SceneKey}\" ({other.GetType().Name}).";
            throw new ArgumentException(taken);
        }
        _byKey[scene.SceneKey] = scene;
        _byType[scene.GetType()] = scene;
        return scene;
    }

    /// <summary>The registered scene of type <typeparamref name="TScene"/> (registering it if needed).</summary>
    public TScene Get<TScene>()
        where TScene : GameScene
        => (TScene)SceneOf(typeof(TScene));

    /// <summary>The scene registered as <paramref name="key"/>, or null.</summary>
    public GameScene? Get(string key) => _byKey.GetValueOrDefault(key);

    /// <summary>Is the scene of type <typeparamref name="TScene"/> running and not paused or asleep?</summary>
    public bool IsActive<TScene>()
        where TScene : GameScene
        => _byType.TryGetValue(typeof(TScene), out var scene) && scene.State == SceneState.Active;

    /// <summary>Is the scene of type <typeparamref name="TScene"/> running (active, paused or asleep)?</summary>
    public bool IsRunning<TScene>()
        where TScene : GameScene
        => _byType.TryGetValue(typeof(TScene), out var scene) && _running.Contains(scene);

    // ── scene changes ────────────────────────────────────────────────────────────────────────────

    /// <summary>Stop the calling scene (from outside a scene's callbacks: every running scene) and start
    /// <typeparamref name="TScene"/> with <paramref name="data"/>. Starting a running scene restarts it.</summary>
    public void Start<TScene>(object? data = null)
        where TScene : GameScene
        => Start(SceneOf(typeof(TScene)), data);

    /// <summary>Start the scene of type <paramref name="sceneType"/>; see <see cref="Start{TScene}"/>.</summary>
    public void Start(Type sceneType, object? data = null) => Start(SceneOf(sceneType), data);

    /// <summary>Start the scene registered as <paramref name="key"/>; see <see cref="Start{TScene}"/>.</summary>
    public void Start(string key, object? data = null) => Start(SceneOf(key), data);

    /// <summary>Start <typeparamref name="TScene"/> on top of the running scenes (a HUD, a pause menu). A scene that is
    /// already running stays as it is; an asleep one wakes (its <see cref="GameScene.OnWake"/> gets
    /// <paramref name="data"/>).</summary>
    public void Launch<TScene>(object? data = null)
        where TScene : GameScene
        => Launch(SceneOf(typeof(TScene)), data);

    /// <summary>Launch the scene registered as <paramref name="key"/>; see <see cref="Launch{TScene}"/>.</summary>
    public void Launch(string key, object? data = null) => Launch(SceneOf(key), data);

    /// <summary>Stop <typeparamref name="TScene"/> if it runs: its Shutdown, then its objects, UI, listeners, timers,
    /// tweens and looping sounds go.</summary>
    public void Stop<TScene>()
        where TScene : GameScene
        => Stop(SceneOf(typeof(TScene)));

    /// <summary>Stop the scene registered as <paramref name="key"/>; see <see cref="Stop{TScene}"/>.</summary>
    public void Stop(string key) => Stop(SceneOf(key));

    /// <summary>Freeze <typeparamref name="TScene"/> (no Update, timers, tweens or object ticks) while it still
    /// draws.</summary>
    public void Pause<TScene>()
        where TScene : GameScene
        => Pause(SceneOf(typeof(TScene)));

    /// <summary>Unfreeze a paused <typeparamref name="TScene"/>.</summary>
    public void Resume<TScene>()
        where TScene : GameScene
        => Resume(SceneOf(typeof(TScene)));

    /// <summary>Put the calling scene (from outside a scene's callbacks: the topmost active one) to sleep and wake
    /// <typeparamref name="TScene"/> (its <see cref="GameScene.OnWake"/> gets <paramref name="data"/>), or start it
    /// with <paramref name="data"/> when it is not running.</summary>
    public void Switch<TScene>(object? data = null)
        where TScene : GameScene
        => Switch(SceneOf(typeof(TScene)), data);

    /// <summary>Switch to the scene registered as <paramref name="key"/>; see <see cref="Switch{TScene}"/>.</summary>
    public void Switch(string key, object? data = null) => Switch(SceneOf(key), data);

    /// <summary>Hide and freeze <typeparamref name="TScene"/> with its state kept (<see cref="GameScene.OnSleep"/>).
    /// </summary>
    public void Sleep<TScene>()
        where TScene : GameScene
    {
        var target = SceneOf(typeof(TScene));
        Schedule(() => Sleep(target));
    }

    /// <summary>Wake an asleep <typeparamref name="TScene"/>: it shows and runs again, and its
    /// <see cref="GameScene.OnWake"/> gets <paramref name="data"/>.</summary>
    public void Wake<TScene>(object? data = null)
        where TScene : GameScene
    {
        var target = SceneOf(typeof(TScene));
        Schedule(() =>
        {
            if (target.State == SceneState.Sleeping)
                Wake(target, data);
        });
    }

    /// <summary>Stop every running scene, top first. <paramref name="immediate"/>: free their objects now rather than
    /// at the end of the frame (the game is closing, or no frame will run).</summary>
    public void StopAll(bool immediate = false)
        => Schedule(() =>
        {
            for (int i = _running.Count - 1; i >= 0; i--)
                StopNow(_running[i], immediate);
        });

    private void Start(GameScene target, object? data) => StartFrom(_calling, target, data);

    /// <summary>Stop <paramref name="caller"/> (null: every running scene) and start <paramref name="target"/>.
    /// </summary>
    internal void StartFrom(GameScene? caller, GameScene target, object? data)
        => Schedule(() =>
        {
            if (caller != null)
                StopNow(caller, immediate: false);
            else
            {
                for (int i = _running.Count - 1; i >= 0; i--)
                    StopNow(_running[i], immediate: false);
            }
            StopNow(target, immediate: false);
            Boot(target, data);
        });

    internal void Launch(GameScene target, object? data)
        => Schedule(() =>
        {
            if (target.State == SceneState.Sleeping)
                Wake(target, data);
            else if (!_running.Contains(target))
                Boot(target, data);
        });

    internal void Stop(GameScene target) => Schedule(() => StopNow(target, immediate: false));

    /// <summary>Stop <paramref name="scene"/> (a scene stopping itself).</summary>
    internal void StopScene(GameScene scene) => Stop(scene);

    internal void Pause(GameScene target)
        => Schedule(() =>
        {
            if (target.State != SceneState.Active)
                return;
            Freeze(target);
            target.State = SceneState.Paused;
            RunCallback(target, target.OnPause);
        });

    internal void Resume(GameScene target)
        => Schedule(() =>
        {
            if (target.State != SceneState.Paused)
                return;
            Thaw(target);
            target.State = SceneState.Active;
            RunCallback(target, target.OnResume);
        });

    internal void Switch(GameScene target, object? data) => SwitchFrom(_calling, target, data);

    /// <summary>Put <paramref name="caller"/> (null: the topmost active scene) to sleep and wake or start
    /// <paramref name="target"/> with <paramref name="data"/>.</summary>
    internal void SwitchFrom(GameScene? caller, GameScene target, object? data)
        => Schedule(() =>
        {
            var sleeper = caller ?? TopmostActive();
            if (sleeper != null && sleeper != target)
                Sleep(sleeper);
            if (target.State == SceneState.Sleeping)
                Wake(target, data);
            else if (!_running.Contains(target))
                Boot(target, data);
        });

    // ── what the changes do ──────────────────────────────────────────────────────────────────────

    private void Boot(GameScene scene, object? data)
    {
        scene.World = _world;
        scene.Manager = this;
        scene.Scenes = new SceneControl(this, scene);
        scene.Root = new SimObject(_world.NextId(), "scene:" + scene.SceneKey);
        _world.Scene.AddObject(scene.Root);
        scene.Add = new ObjectFactory(scene);
        scene.Load = new AssetLoader();
        scene.Cameras = new SceneCameras(_world.Camera);
        scene.Events = new SceneEvents(scene);
        scene.Timers = new SceneTimers();
        scene.Tweens = new SceneTweens();
        scene.Input = new SceneInput(this, _world.Camera);
        scene.Sound = new SceneSound();
        scene.Ui = new SceneUi(_world);
        scene.StartData = data;
        scene.Starts++;
        _running.Add(scene);
        scene.State = SceneState.Preloading;
        RunCallback(scene, () => scene.Init(data));
        RunCallback(scene, scene.Preload);
        scene.State = SceneState.Active;
        RunCallback(scene, scene.Create);
    }

    private void StopNow(GameScene scene, bool immediate)
    {
        if (!_running.Remove(scene))
            return;
        RunCallback(scene, scene.Shutdown);
        scene.Events.RemoveAll();
        scene.Timers.CancelAll();
        scene.Tweens.KillAll();
        scene.Sound.StopLooping();
        scene.Ui.Clear();
        scene.Cameras.Release();
        scene.ClearHudLayers();
        scene.ClearWorldLayers();
        scene.RunCleanups();
        // a scene can be stopped from inside the scene graph's walk (a behaviour's Update): the tree frees the
        // container at the end of the frame then, outside the walk
        if (immediate)
            scene.Root.Free();
        else
            scene.Root.QueueFree();
        scene.State = SceneState.Stopped;
    }

    private void Sleep(GameScene scene)
    {
        if (scene.State is not (SceneState.Active or SceneState.Paused))
            return;
        if (scene.State == SceneState.Active)
            Freeze(scene);
        scene.VisibleBeforeSleep = scene.Root.Visible;
        scene.Root.Visible = false;
        scene.State = SceneState.Sleeping;
        RunCallback(scene, scene.OnSleep);
    }

    private void Wake(GameScene scene, object? data)
    {
        scene.Root.Visible = scene.VisibleBeforeSleep;
        Thaw(scene);
        scene.State = SceneState.Active;
        RunCallback(scene, () => scene.OnWake(data));
    }

    // a frozen scene's objects keep their place and draw, but none of their components or behaviours tick
    private static void Freeze(GameScene scene)
    {
        scene.ProcessModeBeforeFreeze = scene.Root.ProcessMode;
        scene.Root.ProcessMode = ProcessMode.Disabled;
    }

    private static void Thaw(GameScene scene) => scene.Root.ProcessMode = scene.ProcessModeBeforeFreeze;

    private GameScene? TopmostActive()
    {
        for (int i = _running.Count - 1; i >= 0; i--)
        {
            if (_running[i].State == SceneState.Active)
                return _running[i];
        }
        return null;
    }

    private GameScene SceneOf(Type sceneType) => _byType.GetValueOrDefault(sceneType) ?? Register(sceneType);

    /// <summary>The scene registered as <paramref name="key"/>; throws when there is none.</summary>
    internal GameScene SceneFor(string key) => SceneOf(key);

    private GameScene SceneOf(string key)
        => _byKey.GetValueOrDefault(key)
            ?? throw new ArgumentException($"No scene is registered as \"{key}\" (GameConfig.Scenes or Register).");

    // ── callbacks and the change queue ───────────────────────────────────────────────────────────

    /// <summary>Run a scene change now, or right after the scene callback that asked for it returns (so a scene that
    /// stops itself in its Update finishes that Update first, and the running list never changes under a
    /// loop).</summary>
    private void Schedule(Action change)
    {
        if (_callbackDepth > 0)
        {
            _queued.Add(change);
            return;
        }
        _callbackDepth++;
        try
        {
            change();
        }
        finally
        {
            _callbackDepth--;
        }
        RunQueued();
    }

    private void RunQueued()
    {
        while (_callbackDepth == 0 && _queued.Count > 0)
        {
            var change = _queued[0];
            _queued.RemoveAt(0);
            _callbackDepth++;
            try
            {
                change();
            }
            finally
            {
                _callbackDepth--;
            }
        }
    }

    /// <summary>Run one of <paramref name="scene"/>'s callbacks with it as the calling scene.</summary>
    private void RunCallback(GameScene scene, Action callback)
    {
        var previous = EnterCallback(scene);
        try
        {
            callback();
        }
        finally
        {
            ExitCallback(previous);
        }
    }

    /// <summary>Code of <paramref name="scene"/> starts running (a callback, a listener, a timer): scene changes it
    /// asks for come from it and wait until it returns. Pair with <see cref="ExitCallback"/> in a finally.</summary>
    internal GameScene? EnterCallback(GameScene scene)
    {
        var previous = _calling;
        _calling = scene;
        _callbackDepth++;
        return previous;
    }

    /// <summary>The code <see cref="EnterCallback"/> announced returned; the outermost one runs the waiting
    /// changes.</summary>
    internal void ExitCallback(GameScene? previous)
    {
        _callbackDepth--;
        _calling = previous;
        RunQueued();
    }
}

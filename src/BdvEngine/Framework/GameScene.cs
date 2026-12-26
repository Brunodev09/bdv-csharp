namespace BdvEngine;

/// <summary>Where a <see cref="GameScene"/> is in its life.</summary>
public enum SceneState
{
    /// <summary>Registered, not started yet.</summary>
    Idle,

    /// <summary>Inside <see cref="GameScene.Init"/> and <see cref="GameScene.Preload"/>.</summary>
    Preloading,

    /// <summary>Running: its Update, timers, tweens and objects tick, and it draws.</summary>
    Active,

    /// <summary>Frozen but still drawn (a pause menu over the game): no Update, timers, tweens or object
    /// ticks.</summary>
    Paused,

    /// <summary>Hidden and frozen with its state kept (a <see cref="SceneControl.Switch{TScene}"/> away from it, or
    /// <see cref="SceneControl.Sleep{TScene}"/>).</summary>
    Sleeping,

    /// <summary>Shut down: its objects, UI, listeners, timers, tweens and looping sounds are gone.</summary>
    Stopped,
}

/// <summary>
/// One screen of a game (a level, the title, a HUD, a pause menu), the way Phaser structures games. Override the
/// lifecycle methods; the scene-scoped helpers (<see cref="Add"/>, <see cref="Load"/>, <see cref="Cameras"/>,
/// <see cref="Events"/>, <see cref="Timers"/>, <see cref="Tweens"/>, <see cref="Input"/>, <see cref="Sound"/>,
/// <see cref="Ui"/>) clean up after themselves when the scene stops.
/// <code>
/// public sealed class ValleyRoadScene : GameScene
/// {
///     public override void Preload() => Load.Model("coach", "models/stagecoach.glb");
///
///     public override void Create()
///     {
///         Cameras.Main.LookAt(pos: (2, 4, 8), target: (0, 2, -12));
///         Add.Model("coach").At(0, 0, 0).WithBehavior(new StagecoachDrive(speed: 12f));
///         Scenes.Launch&lt;RoadHudScene&gt;();
///     }
/// }
/// </code>
/// Everything a scene adds is a plain <see cref="SimObject"/> with its <see cref="IComponent"/>s and
/// <see cref="IBehavior"/>s, under the scene's own <see cref="Root"/>. A scene instance is kept for the whole game:
/// starting it again runs Init, Preload and Create again on the same object, so reset its fields there.
/// </summary>
public abstract class GameScene
{
    private List<Action>? _cleanups;
    private List<Action>? _hudLayers;
    private List<Action>? _worldLayers;

    /// <summary>The name the scene is registered under (its class name unless given one). Not <c>Key</c>: inside a
    /// scene, <c>Key.Space</c> must name the keyboard key.</summary>
    public string SceneKey { get; internal set; } = "";

    public SceneState State
    {
        get; internal set;
    }

    /// <summary>The world every scene of the game shares: its scene graph, camera and environment (sun, sky,
    /// fog).</summary>
    public World World { get; internal set; } = null!;

    /// <summary>The world's scene graph (the escape hatch to everything, not only this scene's objects).</summary>
    public Scene SceneGraph => World.Scene;

    /// <summary>The viewport the scenes draw into, in logical pixels (0 until the engine's first update, as in
    /// <see cref="Game.ViewportWidth"/>).</summary>
    public int ViewportWidth => Manager.ViewportWidth;

    /// <summary>The viewport the scenes draw into, in logical pixels (0 until the engine's first update).</summary>
    public int ViewportHeight => Manager.ViewportHeight;

    /// <summary>This scene's own container under the world's root: everything <see cref="Add"/> makes goes here, and
    /// stopping the scene frees it with all its children. (Not the world's root: several scenes run at once, and each
    /// frees only what it made.)</summary>
    public SimObject Root { get; internal set; } = null!;

    /// <summary>Starts, stops, pauses, switches and stacks scenes, acting for this scene wherever its code runs (a DOM
    /// button's click handler included): <c>Scenes.Switch&lt;CombatScene&gt;(fight)</c> puts this scene to
    /// sleep.</summary>
    public SceneControl Scenes { get; internal set; } = null!;

    /// <summary>The game's scene manager (what <see cref="Scenes"/> drives).</summary>
    internal SceneManager Manager { get; set; } = null!;

    /// <summary>Makes objects under <see cref="Root"/>: <c>Add.Box(...)</c>, <c>Add.Model("coach")</c>,
    /// <c>Add.Sprite("hero")</c>, <c>Add.Light(...)</c>.</summary>
    public ObjectFactory Add { get; internal set; } = null!;

    /// <summary>Loads assets by key, usually in <see cref="Preload"/>: <c>Load.Model("coach",
    /// "models/coach.glb")</c>.</summary>
    public AssetLoader Load { get; internal set; } = null!;

    /// <summary>The camera: <c>Cameras.Main.LookAt(...)</c>, <c>Follow</c>, <c>Shake</c>, <c>FadeOut</c>.</summary>
    public SceneCameras Cameras { get; internal set; } = null!;

    /// <summary>Named, typed events on the engine's message bus; this scene's listeners end with it.</summary>
    public SceneEvents Events { get; internal set; } = null!;

    /// <summary>Delays and repeats that pause with the scene and end with it.</summary>
    public SceneTimers Timers { get; internal set; } = null!;

    /// <summary>Tweens (move, scale, punch, fade) that pause with the scene and end with it.</summary>
    public SceneTweens Tweens { get; internal set; } = null!;

    /// <summary>Keys and pointer, quiet while a scene above takes the input.</summary>
    public SceneInput Input { get; internal set; } = null!;

    /// <summary>Plays sounds; the looping ones this scene started stop with it.</summary>
    public SceneSound Sound { get; internal set; } = null!;

    /// <summary>This scene's screen UI (a <see cref="Gui.Root"/> of its own), cleared when it stops.</summary>
    public SceneUi Ui { get; internal set; } = null!;

    /// <summary>While this scene runs, scenes below it get no keyboard or pointer input (a modal, a pause
    /// menu).</summary>
    public bool CapturesInput
    {
        get; set;
    }

    /// <summary>First call of a start: the data given to <c>Scenes.Start</c> / <c>Scenes.Launch</c>.</summary>
    public virtual void Init(object? data)
    {
    }

    /// <summary>Load what the scene needs (<see cref="Load"/>), before <see cref="Create"/>.</summary>
    public virtual void Preload()
    {
    }

    /// <summary>Build the scene: objects, camera, UI, listeners, timers.</summary>
    public virtual void Create()
    {
    }

    /// <summary>Every frame while the scene is active, before its objects tick.</summary>
    public virtual void Update(float dt)
    {
    }

    /// <summary>Every fixed physics tick while the scene is active
    /// (<see cref="SceneTree.PhysicsTicksPerSecond"/>).</summary>
    public virtual void FixedUpdate(float fixedDt)
    {
    }

    /// <summary>Draw with <c>Draw.*</c> / <c>SpriteBatcher</c> in the camera's projection, after the world, while the
    /// scene is drawn (active or paused). Scenes draw bottom to top.</summary>
    public virtual void Render2D()
    {
    }

    /// <summary>Draw on top of everything in window pixels, after this scene's <see cref="Ui"/>.</summary>
    public virtual void RenderHud()
    {
    }

    /// <summary>The window (or the editor's viewport) changed size.</summary>
    public virtual void OnResize(int width, int height)
    {
    }

    /// <summary>The scene was paused: frozen, still drawn.</summary>
    public virtual void OnPause()
    {
    }

    /// <summary>The paused scene runs again.</summary>
    public virtual void OnResume()
    {
    }

    /// <summary>The scene was put to sleep (a switch away from it): hidden and frozen, its state kept. Hide what it
    /// shows outside <see cref="Root"/> (a page element, a sound).</summary>
    public virtual void OnSleep()
    {
    }

    /// <summary>The asleep scene was woken (a switch to it, <c>Wake</c> or <c>Launch</c>) and runs again;
    /// <paramref name="data"/> is what that call passed (null if nothing): what to do now that it is back.</summary>
    public virtual void OnWake(object? data)
    {
    }

    /// <summary>The scene is stopping. Its objects, UI, listeners, timers, tweens and looping sounds are released
    /// right after this returns: release only what you made yourself.</summary>
    public virtual void Shutdown()
    {
    }

    /// <summary>Run <paramref name="cleanup"/> when the scene stops (after <see cref="Shutdown"/>), newest first: for
    /// things the scene holds outside its helpers (a page element, a native handle).</summary>
    public void AddCleanup(Action cleanup) => (_cleanups ??= new List<Action>()).Add(cleanup);

    /// <summary>Draw <paramref name="draw"/> in this scene's HUD pass every frame until the scene stops: after
    /// <see cref="RenderHud"/>, under the scenes above and the scene's own fade. How a plugin layers its HUD into a
    /// scene (the web plugin's DOM page).</summary>
    public void AddHudLayer(Action draw) => (_hudLayers ??= new List<Action>()).Add(draw);

    internal void DrawHudLayers()
    {
        if (_hudLayers == null)
            return;
        foreach (var draw in _hudLayers)
            draw();
    }

    internal void ClearHudLayers() => _hudLayers = null;

    /// <summary>Draw <paramref name="draw"/> in this scene's world pass every frame until the scene stops: after the
    /// objects under <see cref="Root"/> were drawn, before <see cref="Render2D"/>. How a renderer plugs into a scene
    /// (<c>UseLit2D</c>: the lit world draws there, and the sprite batch drawn this frame lands on top of it).</summary>
    public void AddWorldLayer(Action draw) => (_worldLayers ??= new List<Action>()).Add(draw);

    internal void DrawWorldLayers()
    {
        if (_worldLayers == null)
            return;
        foreach (var draw in _worldLayers)
            draw();
    }

    internal void ClearWorldLayers() => _worldLayers = null;

    /// <summary>Runs the <see cref="AddCleanup"/> actions, newest first, and forgets them.</summary>
    internal void RunCleanups()
    {
        if (_cleanups == null)
            return;
        var cleanups = _cleanups;
        _cleanups = null;
        for (int i = cleanups.Count - 1; i >= 0; i--)
            cleanups[i]();
    }

    /// <summary>What the last start gave <see cref="Init"/>: a restart from a tool passes it again.</summary>
    internal object? StartData;

    /// <summary>How often this scene has started: a line of <see cref="Create"/> has made its object that many
    /// times.</summary>
    internal int Starts;

    // What a pause or sleep changed on Root, put back when the scene runs again.
    internal ProcessMode ProcessModeBeforeFreeze;
    internal bool VisibleBeforeSleep;
}

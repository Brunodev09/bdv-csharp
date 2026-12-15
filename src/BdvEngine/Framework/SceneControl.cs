namespace BdvEngine;

/// <summary>
/// The game's scenes as one scene drives them: <see cref="GameScene.Scenes"/>. Every call acts for that scene, from
/// wherever its code runs (Update, a timer, a DOM button's click handler, a task's continuation), so
/// <c>Scenes.Switch&lt;CombatScene&gt;()</c> always puts this scene to sleep, never whichever scene is on top.
/// <list type="bullet">
/// <item><see cref="Start{TScene}"/>: stop this scene and start that one.</item>
/// <item><see cref="Launch{TScene}"/>: run that one too, on top (a HUD, a pause menu).</item>
/// <item><see cref="Switch{TScene}"/>: put this scene to sleep and wake or start that one, with data.</item>
/// <item><see cref="Stop()"/>, <see cref="Stop{TScene}"/>, <see cref="Pause{TScene}"/>,
/// <see cref="Resume{TScene}"/>, <see cref="Sleep{TScene}"/>, <see cref="Wake{TScene}"/>.</item>
/// </list>
/// A change asked for during a scene callback happens right after that callback returns. <see cref="Manager"/> is
/// the game's <see cref="SceneManager"/> itself.
/// </summary>
public sealed class SceneControl
{
    private readonly SceneManager _manager;
    private readonly GameScene _owner;

    internal SceneControl(SceneManager manager, GameScene owner)
    {
        _manager = manager;
        _owner = owner;
    }

    /// <summary>The game's scene manager (calls on it act for no particular scene).</summary>
    public SceneManager Manager => _manager;

    /// <summary>The running scenes (active, paused or asleep), bottom to top.</summary>
    public IReadOnlyList<GameScene> Running => _manager.Running;

    /// <summary>Stop this scene and start <typeparamref name="TScene"/> with <paramref name="data"/> (starting this
    /// scene's own type restarts it).</summary>
    public void Start<TScene>(object? data = null)
        where TScene : GameScene
        => _manager.StartFrom(_owner, _manager.Get<TScene>(), data);

    /// <summary>Stop this scene and start the scene registered as <paramref name="key"/>.</summary>
    public void Start(string key, object? data = null) => _manager.StartFrom(_owner, _manager.SceneFor(key), data);

    /// <summary>Run <typeparamref name="TScene"/> as well, on top of the running scenes; an asleep one wakes with
    /// <paramref name="data"/>.</summary>
    public void Launch<TScene>(object? data = null)
        where TScene : GameScene
        => _manager.Launch<TScene>(data);

    /// <summary>Run the scene registered as <paramref name="key"/> as well; see <see cref="Launch{TScene}"/>.</summary>
    public void Launch(string key, object? data = null) => _manager.Launch(key, data);

    /// <summary>Stop this scene.</summary>
    public void Stop() => _manager.StopScene(_owner);

    /// <summary>Stop <typeparamref name="TScene"/> if it runs.</summary>
    public void Stop<TScene>()
        where TScene : GameScene
        => _manager.Stop<TScene>();

    /// <summary>Stop the scene registered as <paramref name="key"/> if it runs.</summary>
    public void Stop(string key) => _manager.Stop(key);

    /// <summary>Freeze <typeparamref name="TScene"/> while it still draws.</summary>
    public void Pause<TScene>()
        where TScene : GameScene
        => _manager.Pause<TScene>();

    /// <summary>Unfreeze a paused <typeparamref name="TScene"/>.</summary>
    public void Resume<TScene>()
        where TScene : GameScene
        => _manager.Resume<TScene>();

    /// <summary>Hide and freeze <typeparamref name="TScene"/> with its state kept.</summary>
    public void Sleep<TScene>()
        where TScene : GameScene
        => _manager.Sleep<TScene>();

    /// <summary>Wake an asleep <typeparamref name="TScene"/>; its <see cref="GameScene.OnWake"/> gets
    /// <paramref name="data"/>.</summary>
    public void Wake<TScene>(object? data = null)
        where TScene : GameScene
        => _manager.Wake<TScene>(data);

    /// <summary>Put this scene to sleep and wake <typeparamref name="TScene"/> (its <see cref="GameScene.OnWake"/>
    /// gets <paramref name="data"/>), or start it with <paramref name="data"/> when it is not running.</summary>
    public void Switch<TScene>(object? data = null)
        where TScene : GameScene
        => _manager.SwitchFrom(_owner, _manager.Get<TScene>(), data);

    /// <summary>Switch to the scene registered as <paramref name="key"/>; see <see cref="Switch{TScene}"/>.</summary>
    public void Switch(string key, object? data = null) => _manager.SwitchFrom(_owner, _manager.SceneFor(key), data);

    /// <summary>The scene of type <typeparamref name="TScene"/> (registering it if needed).</summary>
    public TScene Get<TScene>()
        where TScene : GameScene
        => _manager.Get<TScene>();

    /// <summary>The scene registered as <paramref name="key"/>, or null.</summary>
    public GameScene? Get(string key) => _manager.Get(key);

    /// <summary>Is <typeparamref name="TScene"/> running and not paused or asleep?</summary>
    public bool IsActive<TScene>()
        where TScene : GameScene
        => _manager.IsActive<TScene>();

    /// <summary>Is <typeparamref name="TScene"/> running (active, paused or asleep)?</summary>
    public bool IsRunning<TScene>()
        where TScene : GameScene
        => _manager.IsRunning<TScene>();
}

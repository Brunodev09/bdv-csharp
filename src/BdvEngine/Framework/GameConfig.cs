namespace BdvEngine;

/// <summary>
/// How <see cref="BdvGame.Run"/> starts a game: the window and the first scene.
/// <code>
/// BdvGame.Run(new GameConfig
/// {
///     Title = "Ashen Coach",
///     Width = 1600,
///     Height = 900,
///     StartScene = typeof(ValleyRoadScene),
/// });
/// </code>
/// The usual command-line flags still apply on top: <c>--size WxH</c>, <c>--title</c>, <c>--shot PATH</c> with
/// <c>--frames N</c>, <c>--nostats</c>, <c>--fixed-dt S</c>, <c>--exit-after N</c>, <c>--editor</c>, <c>--gl</c>,
/// <c>--start-scene CombatScene</c> (a value also as <c>--size=WxH</c>).
/// </summary>
public sealed class GameConfig
{
    /// <summary>The window title.</summary>
    public string Title { get; set; } = "BdvEngine";

    /// <summary>Window width in logical pixels.</summary>
    public int Width { get; set; } = 1600;

    /// <summary>Window height in logical pixels.</summary>
    public int Height { get; set; } = 900;

    /// <summary>The <see cref="GameScene"/> subclass that runs first.</summary>
    public Type? StartScene
    {
        get; set;
    }

    /// <summary>What the start scene's <see cref="GameScene.Init"/> receives.</summary>
    public object? StartData
    {
        get; set;
    }

    /// <summary>Other scenes to register up front, so <c>Scenes.Start("key")</c> can find them by key (a scene started
    /// by type registers itself on first use).</summary>
    public IReadOnlyList<Type> Scenes { get; set; } = Array.Empty<Type>();

    /// <summary>Show the FPS overlay. Null: on unless <c>--nostats</c> is passed.</summary>
    public bool? ShowStats
    {
        get; set;
    }

    /// <summary>The frame <c>--shot PATH</c> captures when <c>--frames N</c> does not say.</summary>
    public int ShotFrame { get; set; } = 30;

    /// <summary>Frames per second the loop aims for.</summary>
    public int TargetFps { get; set; } = 60;

    /// <summary>Host the docked editor (F1) when the editor plugin is referenced. Turn off for a shipped
    /// build.</summary>
    public bool Editor { get; set; } = true;

    /// <summary>An object added under a live one is live at once (loaded, in the tree), whatever frame adds it, as in
    /// Godot. A code-first game ported from <see cref="Game"/> that calls <c>Load()</c> itself, and depends on when,
    /// turns it off to keep that timing.</summary>
    public bool AutoLoad { get; set; } = true;

    /// <summary>The GPU backend, for a game that insists on one (MALLEUS and WYRDMARK draw with WebGPU only). Null
    /// keeps the engine's default, <see cref="EngineConfig.GraphicsBackend"/>.</summary>
    public Rhi.GraphicsBackend? GraphicsBackend
    {
        get; set;
    }
}

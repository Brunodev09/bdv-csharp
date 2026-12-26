using BdvEngine.Dev;

namespace BdvEngine;

/// <summary>
/// The entry point of a scene-based game: opens the window, starts <see cref="GameConfig.StartScene"/> and runs the
/// loop until the window closes. A game never touches the window, the GPU or Silk.NET.
/// <code>
/// BdvGame.Run(new GameConfig { Title = "Ashen Coach", StartScene = typeof(ValleyRoadScene) });
/// </code>
/// <c>--selftest framework</c> on the command line runs the framework's own checks instead of the game.
/// </summary>
public static class BdvGame
{
    /// <summary>The scenes of the running game (null before <see cref="Run"/>).</summary>
    public static SceneManager? Scenes => SceneHostGame.Current?.Scenes;

    /// <summary>Open the window and run the game until it closes.</summary>
    public static void Run(GameConfig config)
    {
        var args = LiveHosting.CommandLineArgs();
        if (FrameworkSelfTest.Requested(args))
        {
            Environment.ExitCode = FrameworkSelfTest.Run();
            return;
        }
        if (Lit2DSceneSelfTest.Requested(args))
        {
            Environment.ExitCode = Lit2DSceneSelfTest.Run();
            return;
        }
        if (config.StartScene == null)
            throw new ArgumentException("GameConfig.StartScene is not set: name the GameScene subclass to start with.");
        new Engine(new SceneHostGame(config), EngineConfigFor(config, args)).Run();
    }

    /// <summary>The engine settings for <paramref name="config"/>, with the command line's flags on top (the same flags
    /// <see cref="Sketch.Run"/> reads; the engine reads the rest itself).</summary>
    internal static EngineConfig EngineConfigFor(GameConfig config, string[] args)
    {
        int width = config.Width;
        int height = config.Height;
        if (ArgValue(args, "--size") is { } sizeText && ParseSize(sizeText) is { } size)
        {
            width = size.Width;
            height = size.Height;
        }
        int captureFrame = int.TryParse(ArgValue(args, "--frames"), out var frames) ? frames : config.ShotFrame;
        var engineConfig = new EngineConfig
        {
            Title = ArgValue(args, "--title") ?? config.Title,
            Width = width,
            Height = height,
            TargetFps = config.TargetFps,
            ShowStats = config.ShowStats ?? !args.Contains("--nostats"),
            CapturePath = ArgValue(args, "--shot"),
            CaptureFrame = captureFrame,
            Editor = config.Editor,
        };
        if (config.GraphicsBackend is { } backend)
            engineConfig.GraphicsBackend = backend;
        return engineConfig;
    }

    private static (int Width, int Height)? ParseSize(string text)
    {
        var parts = text.ToLowerInvariant().Split('x');
        bool twoNumbers = parts.Length == 2
            && int.TryParse(parts[0], out _)
            && int.TryParse(parts[1], out _);
        if (!twoNumbers)
            return null;
        return (int.Parse(parts[0]), int.Parse(parts[1]));
    }

    // "--flag value" or "--flag=value". A bare "--flag" followed by another flag has no value: WYRDMARK's "--title"
    // is a switch, and "--title --seed 5" must not name the window "--seed".
    private static string? ArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length; i++)
        {
            bool valueFollows = args[i] == flag
                && i + 1 < args.Length
                && !args[i + 1].StartsWith("--", StringComparison.Ordinal);
            if (valueFollows)
                return args[i + 1];
            if (args[i].StartsWith(flag + "=", StringComparison.Ordinal))
                return args[i][(flag.Length + 1)..];
        }
        return null;
    }
}

/// <summary>
/// The <see cref="Game"/> a <see cref="GameConfig"/> runs: it hands every engine callback to the
/// <see cref="SceneManager"/>, which runs the scenes in order.
/// </summary>
internal sealed class SceneHostGame : Game
{
    private readonly GameConfig _config;
    private Action<float>? _fixedStep;

    public SceneHostGame(GameConfig config) => _config = config;

    /// <summary>The scene-based game this process runs (the latest one started).</summary>
    public static SceneHostGame? Current
    {
        get; private set;
    }

    public SceneManager Scenes { get; private set; } = null!;

    /// <summary>The game's own assembly (the start scene's): where the editor looks for the game's providers.</summary>
    public System.Reflection.Assembly? UserAssembly => _config.StartScene?.Assembly;

    /// <summary>The scene the game starts with.</summary>
    public Type? StartScene => _config.StartScene;

    public override System.Reflection.Assembly GameAssembly => UserAssembly ?? base.GameAssembly;

    public override void Init()
    {
        Current = this;
        // objects a scene adds after the first frame are live at once (loaded, in the tree), like the first frame's
        World.Scene.Tree.AutoLoad = _config.AutoLoad;
        Scenes = new SceneManager(World);
        Scenes.SetViewport(ViewportWidth, ViewportHeight);
        _fixedStep = Scenes.FixedUpdate;
        World.Scene.Tree.AddPhysicsStepper(_fixedStep);
        foreach (var sceneType in _config.Scenes)
            Scenes.Register(sceneType);
        if (SceneStartOverride.Find(UserAssembly) is { } instead)
            Scenes.Start(instead);
        else
            Scenes.Start(_config.StartScene!, _config.StartData);
    }

    public override void Update(double deltaTime)
    {
        Scenes.SetViewport(ViewportWidth, ViewportHeight);
        Scenes.Update((float)deltaTime);
    }

    public override void Render(Shader shader) => Scenes.Render2D(shader);

    public override void OnHud() => Scenes.RenderHud();

    public override void OnResize() => Scenes.Resize(ViewportWidth, ViewportHeight);

    public override void OnShutdown()
    {
        Scenes.StopAll(immediate: true);
        if (_fixedStep != null)
            World.Scene.Tree.RemovePhysicsStepper(_fixedStep);
        if (Current == this)
            Current = null;
    }
}

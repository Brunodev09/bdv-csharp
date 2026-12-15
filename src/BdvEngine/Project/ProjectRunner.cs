using System.Reflection;
using System.Runtime.CompilerServices;
using Silk.NET.Maths;

namespace BdvEngine;

/// <summary>
/// Boots a standard project from its <c>project.json</c> — the whole <c>Program.cs</c> of a standard game is
/// <c>BdvEngine.ProjectRunner.Run(args);</c>. It registers the game's scripts, applies window/render/physics/input
/// settings, creates the autoloads (in order, each ready before the next), then the main scene.
///
/// <para>Command line (after <c>--</c>): the engine's usual <c>--shot out.png --frames N --size WxH --nostats
/// --fixed-dt S --exit-after N --offscreen --editor</c>, plus <c>--scene res://…</c> (start in another scene),
/// <c>--project DIR</c>, <c>--user-dir DIR</c>, <c>--validate</c> (load every scene/resource, report problems,
/// exit 0/1), <c>--stats</c> and <c>--mute</c> (no audio device; see <see cref="AudioManager.Disabled"/>). Games read their own flags with <see cref="Project.Args"/>.</para>
/// </summary>
public static class ProjectRunner
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Run(string[]? args = null)
    {
        var caller = Assembly.GetCallingAssembly();
        ClassDB.RegisterAssembly(caller);
        var argv = Dev.LiveHosting.CommandLineArgs();
        // top-level args (without the program path) or the full command line: keep everything, flags are looked up by name
        Project.Args = new ProjectArgs(args != null && args.Length > 0 ? args : argv);

        var root = Project.Args.Get("project")
                   ?? Project.Find(Directory.GetCurrentDirectory())
                   ?? Project.Find(AppContext.BaseDirectory)
                   ?? (caller.Location is { Length: > 0 } loc ? Project.Find(Path.GetDirectoryName(loc)!) : null)
                   ?? throw new FileNotFoundException("project.json not found (run from the project folder or pass --project DIR)");
        var s = Project.Load(root);
        if (!string.Equals(Path.GetFullPath(Directory.GetCurrentDirectory()).TrimEnd('/'), Project.Root!.TrimEnd('/'), StringComparison.Ordinal))
            Directory.SetCurrentDirectory(Project.Root!);   // relative asset paths resolve from the project, like res://

        var a = Project.Args;
        // --mute: no audio device. AudioManager calls are no-ops and live Web Audio contexts render to a null sink at the
        // wall-clock rate, so a game's audio still runs — measure it silently with BDV_AUDIO_CAPTURE=out.wav.
        if (a.Has("mute"))
            AudioManager.Disabled = true;
        var size = a.Size() is { } sz ? new Vector2D<int>((int)sz.X, (int)sz.Y) : new Vector2D<int>(s.Width, s.Height);
        var config = new EngineConfig
        {
            Title = a.Get("title") ?? s.Title,
            Size = size,
            ShowStats = a.Has("stats") || (s.ShowStats && !a.Has("nostats")),
            CapturePath = a.Get("shot"),
            CaptureFrame = a.Int("frames", 30),
            Editor = s.Editor,
            EditorVisible = a.Has("editor"),
        };
        new Engine(new ProjectGame(), config).Run();
    }
}

/// <summary>The <see cref="Game"/> a standard project runs as. Exposed so a code-first game can host a standard
/// tree inside its own Game: call <see cref="Boot"/> from <c>Init</c>.</summary>
public sealed class ProjectGame : Game
{
    public override void Init()
    {
        if (Project.Args.Has("resave"))
        {
            Dev.LiveHosting.Exit(ProjectValidator.Resave(World) < 0 ? 1 : 0);
            return;
        }
        if (Project.Args.Has("validate"))
        {
            int code = ProjectValidator.Run(World);
            Dev.LiveHosting.Exit(code);
            return;
        }
        Boot(World, Project.Settings);
    }

    /// <summary>Set up a world the standard way: standard tree semantics, physics rate, input map, look,
    /// autoloads, main scene. Returns the main scene's root.</summary>
    public static SimObject? Boot(World world, ProjectSettings s, string? mainScene = null)
    {
        SceneTree.StandardMode = true;
        var tree = world.Scene.Tree;
        tree.PhysicsTicksPerSecond = Math.Max(1, s.PhysicsTickRate);
        world.Scene.Root.Load();          // live from the start: nodes added under it load as they arrive
        Input.LoadMap(s.Input);
        if (s.Environment != null)
            Resources.Load<EnvironmentPreset>(s.Environment).ApplyTo(world.Environment);
        if (s.RenderOverrides != null)
            SettingsJson.Apply(world.Environment, s.RenderOverrides, "project.json render");
        Resources.WatchForChanges = true;

        foreach (var al in s.Autoloads)
        {
            SimObject node;
            if (al.Scene != null)
                node = PackedScene.Load(al.Scene).Instantiate(world);
            else
            {
                node = new SimObject(world.NextId(), al.Name);
                if (al.Script != null)
                    node.AddScript(ClassDB.CreateScript(al.Script));
            }
            node.Name = al.Name;
            tree.RegisterAutoload(al.Name, node);
            tree.Root.AddChild(node);       // enters the tree and is ready before the next autoload is created
        }

        var path = mainScene ?? Project.Args.Get("scene") ?? s.MainScene;
        if (path == null)
        {
            Console.Error.WriteLine("[project] no mainScene in project.json");
            return null;
        }
        return tree.ChangeSceneNow(PackedScene.Load(path));
    }

    private int _frames;

    public override void Update(double deltaTime)
    {
        // --dump-tree [N]: print the tree once, after N frames (default 2)
        if (++_frames == Math.Max(1, Project.Args.Int("dump-tree", 2)) && Project.Args.Has("dump-tree"))
            Console.WriteLine(World.Scene.Tree.DumpTree());
    }

    public override void OnHud() => World.Scene.Tree.DrawHud();
}

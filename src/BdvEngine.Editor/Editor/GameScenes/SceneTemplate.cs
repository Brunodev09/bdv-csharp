using System.Reflection;

namespace BdvEngine.Editor;

/// <summary><b>New ▸ Game scene</b>: a <see cref="GameScene"/> class next to the game's other scenes, in their
/// namespace, with a camera and something to see. It can be started from the Game Scenes panel as soon as it
/// compiles.</summary>
internal static class SceneTemplate
{
    public const string Kind = "gamescene";

    /// <summary>The template for the running game, or null when it is not built from scenes.</summary>
    public static TemplateInfo? ForRunningGame()
    {
        if (SceneHostGame.Current is not { } game)
            return null;
        bool flat = game.World.Camera.Mode == ProjectionMode.Orthographic;
        string? space = game.StartScene?.Namespace;
        return new TemplateInfo(Kind, "Game scene (GameScene)", ".cs", "NewScene", FolderOf(game.StartScene),
            name => Text(EditorTemplates.Identifier(name), space, flat));
    }

    /// <summary>Where the game keeps its scenes: the folder of the one it starts with.</summary>
    private static string FolderOf(MemberInfo? scene)
    {
        bool found = scene != null && EditorShell.Current is not null;
        if (!found)
            return "";
        var shell = EditorShell.Current!;
        if (SourceIndex.FindType(shell, scene!.Name) is not { } place)
            return "";
        string folder = Path.GetRelativePath(shell.ProjectRoot, Path.GetDirectoryName(place.File)!);
        return folder == "." || folder.StartsWith("..", StringComparison.Ordinal) ? "" : folder.Replace('\\', '/');
    }

    private static string Text(string name, string? space, bool flat)
    {
        string create = flat
            ? """
                      Cameras.Main.Use2D().CenterOn(0, 0);
              """
            : """
                      Cameras.Main.Use3D(fovDegrees: 55).LookAt(pos: (0, 5, 10), target: (0, 1, 0));
                      Add.Light(LightType.Directional, new Color(255, 244, 228), intensity: 1.4f,
                          direction: new Vector3(-0.5f, -1f, -0.35f), name: "sun");
                      Add.Plane(24, 24, Materials.Standard("ground", new Color(78, 84, 74)), "ground");
              """;
        string inNamespace = string.IsNullOrEmpty(space) ? "" : $"namespace {space};\n\n";
        return $$"""
            using System.Numerics;
            using BdvEngine;

            {{inNamespace}}/// <summary>{{name}}: say what this scene is for.</summary>
            public sealed class {{name}} : GameScene
            {
                public override void Preload()
                {
                }

                public override void Create()
                {
            {{create}}
                }

                public override void Update(float dt)
                {
                }
            }

            """;
    }
}

using System.Diagnostics;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// "Play in Rewind": starts a project in Rewind, the Mac app that runs a BdvEngine game, keeps its last 30 seconds and
/// pins comments to the world when you pause (the engine's side is <c>Dev/Rewind</c>). The project's folder is opened
/// with the app, as Finder would; Rewind builds it and plays it from the files on disk. Off the Mac, or without the
/// app, the editor does not show it.
/// </summary>
internal static class RewindLauncher
{
    /// <summary>Another place to look for the app (its .app folder).</summary>
    public const string AppVariable = "BDV_REWIND_APP";

    public const string Help =
        "(is the app there, can it play this project) | play?project=<folder> (default: this one)";

    private static readonly Lazy<string?> _app = new(FindApp);

    /// <summary>The app's folder, or null when it is not installed.</summary>
    public static string? App => _app.Value;

    private static string? FindApp()
    {
        if (!OperatingSystem.IsMacOS())
            return null;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string?[] places =
        {
            Environment.GetEnvironmentVariable(AppVariable),
            Path.Combine(home, "Applications", "Rewind.app"),
            "/Applications/Rewind.app",
        };
        return places.FirstOrDefault(place => !string.IsNullOrEmpty(place) && Directory.Exists(place));
    }

    /// <summary>Why Rewind cannot play <paramref name="project"/>, or null when it can.</summary>
    public static string? Problem(string project)
    {
        if (App == null)
            return "Rewind is not installed (~/Applications/Rewind.app)";
        if (!Directory.Exists(project))
            return "Rewind plays projects, not single files: a sketch has no folder of its own";
        bool playable = Directory.GetFiles(project, "*.csproj").Length == 1
            || File.Exists(Path.Combine(project, "index.html"));
        return playable ? null : "Rewind needs a folder with one .csproj, or a web game's index.html";
    }

    /// <summary>The program and arguments that hand <paramref name="project"/> to the app.</summary>
    private static ProcessStartInfo Command(string project)
    {
        var start = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, RedirectStandardError = true };
        start.ArgumentList.Add("-a");
        start.ArgumentList.Add(App!);
        start.ArgumentList.Add(project);
        return start;
    }

    /// <summary>Play <paramref name="project"/> in Rewind; the game in this editor pauses, so only one of them
    /// runs.</summary>
    public static void Play(EditorShell shell, string project)
    {
        try
        {
            Start(shell, project);
        }
        catch (Exception problem)
        {
            shell.Notify(problem.Message, EditorTheme.Err);
        }
    }

    private static void Start(EditorShell shell, string project)
    {
        if (Problem(project) is { } why)
            throw new InvalidOperationException(why);
        using var open = Process.Start(Command(project))!;
        string said = open.StandardError.ReadToEnd();
        open.WaitForExit();
        if (open.ExitCode != 0)
            throw new InvalidOperationException($"Rewind did not open: {said.Trim()}");
        shell.Playing = false;
        bool unsaved = shell.SceneDirty || shell.Source.AnyDirty;
        string name = Path.GetFileName(project);
        if (unsaved)
            shell.Notify($"{name} plays in Rewind as last saved: your unsaved edits are not in it", EditorTheme.Warn);
        else
            shell.Notify($"{name} plays in Rewind · this one is paused", EditorTheme.Ok);
    }

    /// <summary><c>/editor/rewind</c>.</summary>
    public static JsonObject Handle(EditorShell shell, string command, IDictionary<string, string> query)
    {
        string project = EditorApiRoutes.Q(query, "project") ?? shell.ProjectRoot;
        switch (command)
        {
            case "":
                return new JsonObject
                {
                    ["app"] = App,
                    ["project"] = project,
                    ["canPlay"] = Problem(project) == null,
                    ["problem"] = Problem(project),
                };
            case "play":
                Start(shell, project);
                return new JsonObject { ["playing"] = project };
            default:
                throw new ArgumentException($"unknown command rewind/{command}: {Help}");
        }
    }
}

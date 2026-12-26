using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>"Start here after every reload": the scene the game starts with while you work on it, instead of playing up
/// to it after each save. Kept by the editor's host for this session, per project; the game reads it through
/// <see cref="SceneStartOverride"/>.</summary>
internal static class SceneStartPin
{
    private static string KeyOf(EditorShell shell) => "startscene:" + shell.ProjectRoot;

    public static string? Current
        => Environment.GetEnvironmentVariable(SceneStartOverride.Variable) is { Length: > 0 } name
        ? name
        : null;

    /// <summary>Start with <paramref name="scene"/> from the next reload on (null: as the game says).</summary>
    public static void Set(EditorShell shell, string? scene)
    {
        Environment.SetEnvironmentVariable(SceneStartOverride.Variable, scene);
        if (shell.Host?.Store is not { } store)
            return;
        if (scene == null)
            store.Remove(KeyOf(shell));
        else
            store[KeyOf(shell)] = scene;
    }

    /// <summary>A shell starts: another project was opened since the pin was set, so take this project's.</summary>
    public static void Apply(EditorShell shell)
    {
        if (shell.Host?.Store is not { } store)
            return;
        bool anyPinned = store.Keys.Any(key => key.StartsWith("startscene:", StringComparison.Ordinal));
        if (anyPinned)
            Environment.SetEnvironmentVariable(SceneStartOverride.Variable,
                store.TryGetValue(KeyOf(shell), out var own) ? own : null);
    }
}

/// <summary>After the reload that adding an object causes: select the new object once its scene has made it.</summary>
internal static class SceneArrival
{
    private const double GiveUpAfterSeconds = 20;

    private static string KeyOf(EditorShell shell) => "sceneobject:" + shell.ProjectRoot;

    public static void Expect(EditorShell shell, string scene, string name)
    {
        if (shell.Host?.Store is not { } store)
            return;
        double until = DateTime.UtcNow.TimeOfDay.TotalSeconds + GiveUpAfterSeconds;
        var expected = new JsonObject { ["scene"] = scene, ["name"] = name, ["until"] = until };
        store[KeyOf(shell)] = expected.ToJsonString();
    }

    /// <summary>True when there is nothing (more) to wait for.</summary>
    public static bool Select(EditorShell shell)
    {
        if (shell.Host?.Store is not { } store || !store.TryGetValue(KeyOf(shell), out var text))
            return true;
        var expected = JsonNode.Parse(text)!.AsObject();
        string scene = expected["scene"]!.ToString();
        string name = expected["name"]!.ToString();
        var running = SceneBoard.Manager?.Running.FirstOrDefault(known => known.GetType().Name == scene);
        var made = running?.Root.Children.LastOrDefault(child => child.Name == name);
        bool late = DateTime.UtcNow.TimeOfDay.TotalSeconds > expected["until"]!.GetValue<double>();
        if (made == null && !late)
            return false;
        store.Remove(KeyOf(shell));
        if (made != null)
            shell.Select(made);
        return true;
    }
}

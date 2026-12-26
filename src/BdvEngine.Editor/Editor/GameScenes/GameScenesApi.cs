using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary><c>/editor/scenes…</c>: the Game Scenes panel for tools and agents.</summary>
internal sealed class GameScenesApi
{
    public const string Help = "(list) | detail?scene= | code (what every scene's code does) | "
        + "act?scene=&do=start|launch|switch|restart|pause|resume|sleep|wake|stop | set?scene=&field=&value=<json> | "
        + "timer?scene=&index=&do=fire|cancel | send?scene=&event=&data=<json> | "
        + "add?scene=&kind=box|sphere|cylinder|plane|light|sun|model|sprite|container&name=&at=x,y,z&asset="
        + "&preview=1 | "
        + "startat?scene= (empty: as the game says) | show?scene=";

    private readonly GameScenesPanel _panel;

    public GameScenesApi(GameScenesPanel panel) => _panel = panel;

    public JsonObject Handle(EditorShell shell, string command, IDictionary<string, string> query)
    {
        string Need(string key)
            => EditorApiRoutes.Q(query, key) is { Length: > 0 } value ? value
                : throw new ArgumentException($"{key}= is required");
        SceneEntry Scene() => _panel.Board.Find(Need("scene"));
        switch (command)
        {
            case "":
                return List();
            case "detail":
                return Detail(Scene());
            case "code":
                return _panel.Scripts.ReadNow().DeepClone().AsObject();
            case "act":
                _panel.Board.Act(Need("do"), Scene());
                return List();
            case "set":
                return SetField(Running(Scene()), Need("field"), Need("value"));
            case "timer":
                return Timer(Running(Scene()), EditorApiRoutes.I(query, "index") ?? 0, Need("do"));
            case "send":
                return Send(Running(Scene()), Need("event"), EditorApiRoutes.Q(query, "data"));
            case "add":
                return Add(shell, Scene(), query, Need("kind"));
            case "startat":
                SceneStartPin.Set(shell, EditorApiRoutes.Q(query, "scene") is { Length: > 0 } ? Scene().Name : null);
                return List();
            case "show":
                _panel.Choose(Scene().Name);
                return Detail(Scene());
            default:
                throw new ArgumentException($"unknown command scenes/{command}: {Help}");
        }
    }

    private static GameScene Running(SceneEntry entry)
        => entry is { Running: true, Scene: { } scene }
            ? scene
            : throw new InvalidOperationException(
                $"{entry.Name} is not running (scenes/act?scene={entry.Name}&do=launch)");

    private JsonObject List()
    {
        var scenes = new JsonArray();
        foreach (var entry in _panel.Board.All())
        {
            scenes.Add(new JsonObject
            {
                ["name"] = entry.Name,
                ["key"] = entry.Scene?.SceneKey,
                ["state"] = entry.State.ToString().ToLowerInvariant(),
                ["running"] = entry.Running,
                ["objects"] = entry.Running ? entry.Scene!.Root.Children.Count : 0,
            });
        }
        return new JsonObject
        {
            ["usesScenes"] = SceneBoard.Manager != null,
            ["scenes"] = scenes,
            ["startsAt"] = SceneStartPin.Current,
        };
    }

    private JsonObject Detail(SceneEntry entry)
    {
        var detail = new JsonObject
        {
            ["name"] = entry.Name,
            ["type"] = entry.Type.FullName,
            ["state"] = entry.State.ToString().ToLowerInvariant(),
        };
        if (entry is not { Running: true, Scene: { } scene })
            return detail;
        detail["root"] = NodePaths.PathOf(scene.Root);
        detail["objects"] = new JsonArray(scene.Root.Children.Select(child => (JsonNode)child.Name).ToArray());
        detail["fields"] = Fields(scene);
        detail["timers"] = Timers(scene);
        detail["listeners"] = Listeners(scene);
        detail["tweens"] = scene.Tweens.ActiveCount;
        var assets = new JsonArray();
        foreach (string key in scene.Load.Keys)
        {
            var asset = AssetLoader.Describe(key);
            string? type = asset?.Type.ToString().ToLowerInvariant();
            assets.Add(new JsonObject { ["key"] = key, ["type"] = type, ["path"] = asset?.Path });
        }
        detail["assets"] = assets;
        return detail;
    }

    private JsonArray Fields(GameScene scene)
    {
        var fields = new JsonArray();
        foreach (var field in _panel.Board.Fields(scene.GetType()))
        {
            object? value = field.Get(scene);
            fields.Add(new JsonObject
            {
                ["name"] = field.Name,
                ["type"] = ReflectionEditorModel.ShortType(field.Type),
                ["canWrite"] = field.CanWrite,
                ["value"] = AuthoringOverrides.ToJsonSafe(value) ?? ObjectInspector.SafeToString(value),
            });
        }
        return fields;
    }

    private static JsonArray Timers(GameScene scene)
    {
        var timers = new JsonArray();
        foreach (var timer in scene.Timers.Waiting)
        {
            timers.Add(new JsonObject
            {
                ["calls"] = SceneBoard.NameOf(timer.Callback ?? (Delegate?)timer.FrameCallback),
                ["remaining"] = MathF.Round(timer.Remaining, 3),
                ["interval"] = timer.Interval,
                ["left"] = timer.CallsLeft < 0 ? null : timer.CallsLeft,
                ["everyFrame"] = timer.FrameCallback != null,
            });
        }
        return timers;
    }

    private static JsonArray Listeners(GameScene scene)
    {
        var listeners = new JsonArray();
        foreach (var (name, handler, once) in scene.Events.Listeners)
        {
            var payload = SceneBoard.PayloadOf(handler);
            listeners.Add(new JsonObject
            {
                ["event"] = name,
                ["calls"] = SceneBoard.NameOf(handler),
                ["data"] = payload != null ? ReflectionEditorModel.ShortType(payload) : null,
                ["once"] = once,
            });
        }
        return listeners;
    }

    private JsonObject SetField(GameScene scene, string name, string value)
    {
        var field = _panel.Board.Fields(scene.GetType()).FirstOrDefault(known => known.Name == name)
            ?? throw new ArgumentException($"{scene.GetType().Name} has no field {name}");
        if (!field.CanWrite)
            throw new InvalidOperationException($"{name} is read-only");
        field.Set(scene, AuthoringOverrides.FromJson(Json(value), field.Type));
        return new JsonObject { ["field"] = name, ["value"] = AuthoringOverrides.ToJsonSafe(field.Get(scene)) };
    }

    // a bare word is a string: value=ready
    private static JsonNode? Json(string text)
    {
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    private static JsonObject Timer(GameScene scene, int index, string action)
    {
        var timers = scene.Timers.Waiting.ToList();
        if (index < 0 || index >= timers.Count)
            throw new ArgumentException($"no timer {index}: {scene.GetType().Name} has {timers.Count}");
        var timer = timers[index];
        string calls = SceneBoard.NameOf(timer.Callback ?? (Delegate?)timer.FrameCallback);
        switch (action)
        {
            case "fire":
                SceneBoard.Manager!.RunAs(scene, () => timer.Callback?.Invoke());
                break;
            case "cancel":
                timer.Cancel();
                break;
            default:
                throw new ArgumentException($"no timer action '{action}' (have: fire, cancel)");
        }
        return new JsonObject { ["timer"] = calls, ["did"] = action };
    }

    /// <summary>Send an event the scene listens to; <paramref name="data"/> becomes the type its listener
    /// takes.</summary>
    private static JsonObject Send(GameScene scene, string name, string? data)
    {
        var heard = scene.Events.Listeners.FirstOrDefault(known
            => known.Name == name || known.Name.EndsWith("." + name));
        if (heard.Handler == null)
            throw new ArgumentException($"{scene.GetType().Name} does not listen to {name}");
        if (SceneBoard.PayloadOf(heard.Handler) is not { } type)
        {
            scene.Events.Emit(heard.Name);
            return new JsonObject { ["sent"] = heard.Name };
        }
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true, IncludeFields = true };
        object payload = JsonSerializer.Deserialize(data ?? "{}", type, options)
            ?? throw new ArgumentException($"data= must be a {type.Name} as JSON");
        scene.Events.Emit(heard.Name, payload);
        return new JsonObject { ["sent"] = heard.Name, ["data"] = payload.ToString() };
    }

    private JsonObject Add(EditorShell shell, SceneEntry entry, IDictionary<string, string> query, string kind)
    {
        string name = EditorApiRoutes.Q(query, "name") is { Length: > 0 } given ? given : kind;
        var at = EditorApiRoutes.Q(query, "at") is { Length: > 0 } text ? Point(text) : _panel.NewObjectPlace();
        bool write = !EditorApiRoutes.B(query, "preview");
        var changes = _panel.AddObject(entry.Name, kind, name, at, EditorApiRoutes.Q(query, "asset"), write);
        var files = new JsonArray();
        foreach (var change in changes)
        {
            files.Add(new JsonObject
            {
                ["file"] = CreationSites.Relative(change.File, shell.ProjectRoot),
                ["line"] = change.Line,
                ["added"] = new JsonArray(change.Added.Select(code => (JsonNode)code).ToArray()),
            });
        }
        return new JsonObject { ["written"] = write, ["changes"] = files };
    }

    private static Vector3 Point(string text)
    {
        var numbers = text.Split(',').Select(part => float.Parse(part, CultureInfo.InvariantCulture)).ToArray();
        return numbers.Length switch
        {
            2 => new Vector3(numbers[0], numbers[1], 0),
            3 => new Vector3(numbers[0], numbers[1], numbers[2]),
            _ => throw new ArgumentException("at= is x,y or x,y,z"),
        };
    }
}

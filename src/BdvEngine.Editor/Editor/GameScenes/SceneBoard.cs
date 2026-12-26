using System.Reflection;
using System.Runtime.CompilerServices;

namespace BdvEngine.Editor;

/// <summary>One scene class of a <see cref="BdvGame"/> game, with its instance once the game has made one.</summary>
internal sealed record SceneEntry(Type Type, GameScene? Scene)
{
    public string Name => Type.Name;

    public SceneState State => Scene?.State ?? SceneState.Idle;

    public bool Running
        => State is SceneState.Preloading or SceneState.Active or SceneState.Paused or SceneState.Sleeping;
}

/// <summary>
/// The running game's <see cref="GameScene"/>s as the editor sees them: which there are, what each holds, and the
/// changes the Game Scenes panel and <c>/editor/scenes</c> ask for. One per editor shell, so a hot reload starts it
/// afresh.
/// </summary>
internal sealed class SceneBoard
{
    /// <summary>What <see cref="Act"/> understands.</summary>
    public static readonly string[] Verbs =
    {
        "start", "launch", "switch", "restart", "pause", "resume", "sleep", "wake", "stop",
    };

    private readonly Dictionary<Type, IReadOnlyList<MemberDesc>> _fields = new();
    private Type[]? _sceneTypes;

    /// <summary>The running game's scene manager; null for a game not built from scenes.</summary>
    public static SceneManager? Manager => BdvGame.Scenes;

    private static Assembly? GameAssembly => SceneHostGame.Current?.UserAssembly;

    /// <summary>Every scene class: the running ones top to bottom as they are stacked, then the others by
    /// name.</summary>
    public IReadOnlyList<SceneEntry> All()
    {
        if (Manager is not { } manager)
            return Array.Empty<SceneEntry>();
        var entries = manager.Running.Reverse().Select(scene => new SceneEntry(scene.GetType(), scene)).ToList();
        var known = manager.Registered.ToDictionary(scene => scene.GetType());
        _sceneTypes ??= GameAssembly is { } game ? SceneStartOverride.SceneTypes(game).ToArray() : Type.EmptyTypes;
        var resting = _sceneTypes.Concat(known.Keys)
            .Distinct()
            .Where(type => entries.All(entry => entry.Type != type))
            .OrderBy(type => type.Name, StringComparer.Ordinal)
            .Select(type => new SceneEntry(type, known.GetValueOrDefault(type)));
        entries.AddRange(resting.ToList());
        return entries;
    }

    /// <summary>The scene class named <paramref name="name"/> (its class name, or the key it runs under).</summary>
    public SceneEntry Find(string name)
    {
        var scenes = All();
        if (scenes.FirstOrDefault(entry => entry.Name == name || entry.Scene?.SceneKey == name) is { } found)
            return found;
        string have = string.Join(", ", scenes.Select(entry => entry.Name));
        throw new ArgumentException($"no scene named {name} (have: {have})");
    }

    /// <summary>The running scene that made <paramref name="node"/>, or null.</summary>
    public static GameScene? SceneOf(SimObject node)
    {
        if (Manager is not { } manager)
            return null;
        for (var place = node; place != null; place = place.Parent)
        {
            foreach (var scene in manager.Running)
            {
                if (ReferenceEquals(scene.Root, place))
                    return scene;
            }
        }
        return null;
    }

    /// <summary>Change a scene: one of <see cref="Verbs"/>. A scene that throws while it starts is stopped again, and
    /// what it threw is reported.</summary>
    public void Act(string verb, SceneEntry entry)
    {
        var manager = Manager ?? throw new InvalidOperationException("this game is not built from GameScenes");
        var scene = entry.Scene ?? manager.Register(entry.Type);
        try
        {
            Apply(manager, verb, scene);
        }
        catch (Exception problem) when (problem is not ArgumentOutOfRangeException)
        {
            StopBroken(manager, scene);
            var cause = problem.GetBaseException();
            string where = $"{entry.Name} failed on {verb}: {cause.GetType().Name}: {cause.Message}";
            throw new InvalidOperationException(where, problem);
        }
    }

    private static void Apply(SceneManager manager, string verb, GameScene scene)
    {
        switch (verb)
        {
            case "start":
                manager.StartAlone(scene, scene.StartData);
                break;
            case "launch":
                manager.Launch(scene, scene.StartData);
                break;
            case "switch":
                manager.Switch(scene, scene.StartData);
                break;
            case "restart":
                manager.Restart(scene);
                break;
            case "pause":
                manager.Pause(scene);
                break;
            case "resume":
                manager.Resume(scene);
                break;
            case "sleep":
                manager.PutToSleep(scene);
                break;
            case "wake":
                manager.WakeUp(scene);
                break;
            case "stop":
                manager.Stop(scene);
                break;
            default:
                string known = string.Join(", ", Verbs);
                throw new ArgumentOutOfRangeException(nameof(verb), $"no scene action '{verb}' (have: {known})");
        }
    }

    // half-created, its Update would throw every frame
    private static void StopBroken(SceneManager manager, GameScene scene)
    {
        try
        {
            manager.Stop(scene);
        }
        catch (Exception problem)
        {
            string reason = problem.GetBaseException().Message;
            Console.Error.WriteLine($"[editor] {scene.SceneKey} also failed to stop: {reason}");
        }
    }

    /// <summary>The fields and plain properties the game's own scene classes declare, private ones included: a scene's
    /// state is usually private (<c>_score</c>), and seeing it is the point.</summary>
    public IReadOnlyList<MemberDesc> Fields(Type sceneType)
    {
        if (_fields.TryGetValue(sceneType, out var known))
            return known;
        var fields = new List<MemberDesc>();
        const BindingFlags Declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.DeclaredOnly;
        for (var type = sceneType; type != null && type != typeof(GameScene); type = type.BaseType)
        {
            foreach (var member in type.GetMembers(Declared))
            {
                if (Describe(member, fields.Count) is { } described)
                    fields.Add(described);
            }
        }
        return _fields[sceneType] = fields;
    }

    private static MemberDesc? Describe(MemberInfo member, int order)
    {
        if (member.IsDefined(typeof(CompilerGeneratedAttribute), false))
            return null;
        switch (member)
        {
            case FieldInfo field:
                return new MemberDesc
                {
                    Name = field.Name,
                    Label = field.Name,
                    Type = field.FieldType,
                    Member = field,
                    CanWrite = !field.IsInitOnly,
                    IsPlain = true,
                    Order = order,
                };
            case PropertyInfo property when IsStored(property):
                return new MemberDesc
                {
                    Name = property.Name,
                    Label = property.Name,
                    Type = property.PropertyType,
                    Member = property,
                    CanWrite = property.SetMethod != null,
                    IsPlain = true,
                    Order = order,
                };
            default:
                return null;
        }
    }

    // an auto-property: reading it runs none of the game's code
    private static bool IsStored(PropertyInfo property)
        => property.GetMethod is { } getter
            && property.GetIndexParameters().Length == 0
            && getter.IsDefined(typeof(CompilerGeneratedAttribute), false);

    /// <summary>What a timer or a listener calls, as written: <c>YardScene.DropCrate</c>.</summary>
    public static string NameOf(Delegate? callback)
        => callback == null ? "?" : CreationSites.PrettyMethod(callback.Method);

    /// <summary>What kind of data a listener's event carries, or null for none.</summary>
    public static Type? PayloadOf(Delegate handler)
        => handler.Method.GetParameters() is [{ } payload] ? payload.ParameterType : null;
}

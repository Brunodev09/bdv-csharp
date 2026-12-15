using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────
//  The editor's model of a project — the concepts every panel is written against (scripts and their exported
//  members, signals and connections, groups, scene instances and overrides, scenes and saving, resources,
//  project.json, templates, links from nodes to plain C# objects). StandardEditorModel binds them to the engine's
//  standard project model (BdvEngine/Project, see Project/EDITOR_API.md); ReflectionEditorModel is the
//  reflection-only base it extends. Another model plugs in with [EditorModel(priority)] — highest wins.
// ─────────────────────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Marks an <see cref="IEditorModel"/> implementation for discovery (highest priority wins).</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class EditorModelAttribute : Attribute
{
    public int Priority
    {
        get;
    }
    public EditorModelAttribute(int priority = 0) => Priority = priority;
}

/// <summary>Optional extras for plain objects shown in the inspector (besides the engine's <see cref="IInspectable"/>).</summary>
public interface IInspectorExtras
{
    /// <summary>A world position to focus the camera on.</summary>
    Vector3? InspectorFocus => null;
    /// <summary>Extra rows (label, value) shown above the reflected members; values that are objects become links.</summary>
    IEnumerable<KeyValuePair<string, object?>>? InspectorRows => null;
}

/// <summary>Show this member in the inspector even if it is private (or a computed property).</summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class InspectAttribute : Attribute
{
    public string? Label
    {
        get; init;
    }
    public string? Category
    {
        get; init;
    }
}

/// <summary>Link a scene node to plain objects without touching its metadata (the engine's convention is
/// <c>node.SetMeta("entity", obj)</c> / <see cref="Inspectables.Link"/>; this registry is for objects the game can't
/// or won't make <c>[Inspectable]</c>).</summary>
public static class EditorLinks
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SimObject, List<object>> _links = new();

    public static void Register(SimObject node, object target)
    {
        var list = _links.GetOrCreateValue(node);
        if (!list.Contains(target))
            list.Add(target);
    }

    public static void Unregister(SimObject node, object target)
    {
        if (_links.TryGetValue(node, out var list))
            list.Remove(target);
    }

    public static IReadOnlyList<object> Of(SimObject node) => _links.TryGetValue(node, out var l) ? l : Array.Empty<object>();
}

public enum ScriptKind
{
    Script, Component, Behavior
}

/// <summary>One "script" attached to a node (a NodeScript, a behaviour or a component).</summary>
public sealed record ScriptInfo(object Instance, string Title, ScriptKind Kind)
{
    public bool IsNodeScript => Instance is NodeScript;
}

/// <summary>A connection leaving a signal: target node (when by name), method, flags, and whether a scene saves it.</summary>
public sealed record EditorConnection(string Target, string Method, object? TargetObject, SimObject? TargetNode = null,
                                      string Flags = "", bool Persistent = false, string? SavedIn = null);

public sealed record EditorSignal(string Name, object Owner, string OwnerTitle, string Signature, IReadOnlyList<EditorConnection> Connections,
                                  bool BuiltIn = false, object? EngineInfo = null);

/// <summary>A node that is an instance of a scene/prefab/model file.</summary>
public sealed record SceneInstanceInfo(SimObject Root, string Path, string Kind, bool IsRoot);

public sealed record ResourceInfo(string Path, string Kind, long Bytes);

/// <summary>A "New …" template: <see cref="Create"/> returns the file content for a chosen name.</summary>
public sealed record TemplateInfo(string Kind, string Title, string Extension, string DefaultName, string Folder, Func<string, string> Create);

/// <summary>project.json as the editor understands it (unknown keys are kept in <see cref="Raw"/>).</summary>
public sealed class ProjectInfo
{
    public string? File;
    public string? Name;
    public string? MainScene;
    public string? Environment;
    public List<KeyValuePair<string, string>> Autoloads = new();
    public List<KeyValuePair<string, string[]>> InputMap = new();
    public JsonObject? Raw;
}

/// <summary>The project model the editor panels are written against (see the file header).</summary>
public interface IEditorModel
{
    string Name
    {
        get;
    }
    /// <summary>A standard project (project.json + scenes): edit mode, scene saving, overrides.</summary>
    bool IsStandard
    {
        get;
    }

    // nodes
    IEnumerable<ScriptInfo> Scripts(SimObject node);
    IReadOnlyList<MemberDesc> Members(Type type);
    IReadOnlyList<Type> AttachableScripts();
    object CreateScript(Type type);
    IReadOnlyList<EditorSignal> Signals(SimObject node);
    IEnumerable<(object Target, string Method)> CompatibleMethods(SimObject target, EditorSignal signal);
    bool Connect(SimObject from, EditorSignal signal, SimObject to, string method, bool deferred, bool oneShot, out string message);
    bool Disconnect(SimObject from, EditorSignal signal, EditorConnection connection);
    IReadOnlyList<string> Groups(SimObject node);
    bool IsPersistentGroup(SimObject node, string group);
    bool SetGroup(SimObject node, string group, bool member);
    string? UniqueName(SimObject node);
    SceneInstanceInfo? InstanceOf(SimObject node);
    bool IsOverridden(SimObject node, object target, MemberDesc member);
    bool RevertOverride(SimObject node, object target, MemberDesc member);
    IEnumerable<KeyValuePair<string, object>> Links(SimObject node);
    SimObject PickRoot(SimObject hit);

    // scenes
    string? ScenePath(World world);
    SimObject? EditedSceneRoot(World world);
    bool SaveScene(World world, string? path, out string message);
    SimObject? InstanceScene(World world, string path, SimObject parent, out string message);
    /// <summary>Make <paramref name="node"/> part of the scene <paramref name="parent"/> is saved with (and add it).</summary>
    void AddOwnedNode(SimObject parent, SimObject node);
    void MarkDirty(SimObject node);
    bool IsDirty(World world);

    // project
    ProjectInfo? Project(string? root);
    IEnumerable<ResourceInfo> Resources(string root);
    IReadOnlyList<TemplateInfo> Templates();
}

public static class EditorModels
{
    private static IEditorModel? _current;

    /// <summary>The model in use: the highest-priority <see cref="EditorModelAttribute"/> implementation found in the
    /// engine or the game (<see cref="StandardEditorModel"/> by default).</summary>
    public static IEditorModel Current => _current ??= Discover();

    public static void Use(IEditorModel model) => _current = model;

    private static IEditorModel Discover()
    {
        IEditorModel? best = null;
        int bestPri = int.MinValue;
        var asms = new List<Assembly> { typeof(SimObject).Assembly };
        var entry = Assembly.GetEntryAssembly();
        if (entry != null && entry != asms[0])
            asms.Add(entry);
        foreach (var a in asms)
        {
            Type[] types;
            try
            {
                types = a.GetTypes();
            }
            catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
            foreach (var t in types)
            {
                if (t.IsAbstract || !typeof(IEditorModel).IsAssignableFrom(t))
                    continue;
                var attr = t.GetCustomAttribute<EditorModelAttribute>();
                if (attr == null || attr.Priority <= bestPri)
                    continue;
                try
                {
                    best = (IEditorModel)Activator.CreateInstance(t)!;
                    bestPri = attr.Priority;
                }
                catch { }
            }
        }
        return best ?? new StandardEditorModel();
    }
}

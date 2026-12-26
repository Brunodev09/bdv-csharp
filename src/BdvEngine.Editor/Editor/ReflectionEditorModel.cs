using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// The reflection-only base of the editor's model (<see cref="StandardEditorModel"/> extends it):
/// <list type="bullet">
/// <item>Scripts = a node's behaviours and components.</item>
/// <item>Members = public fields and settable properties; <c>[Export*]</c>-style attributes (matched by name) first.</item>
/// <item>Signals = public C# events on the scripts; connections are the delegates' invocation lists (read-only).</item>
/// <item>Scene instances = nodes imported from a <c>.prefab.json</c> / <c>.glb</c> (<see cref="SimObject.Source"/>).</item>
/// <item>Scenes save through <see cref="World.SaveScene"/>; resources are the project's data files.</item>
/// </list>
/// </summary>
public class ReflectionEditorModel : IEditorModel
{
    public virtual string Name => "reflection";
    public virtual bool IsStandard => false;

    // ── nodes ────────────────────────────────────────────────────────────────

    public virtual IEnumerable<ScriptInfo> Scripts(SimObject node)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var b in node.Behaviors)
            if (seen.Add(b))
                yield return new ScriptInfo(b, Title(b), ScriptKind.Behavior);
        foreach (var c in node.Components)
            if (seen.Add(c))
                yield return new ScriptInfo(c, Title(c), ScriptKind.Component);
    }

    protected static string Title(object o)
    {
        var tn = o.GetType().Name;
        string? n = o switch
        {
            NodeScript => null,
            IComponent c => c.Name,
            IBehavior b => b.Name,
            _ => null
        };
        return string.IsNullOrEmpty(n) || string.Equals(n, tn, StringComparison.OrdinalIgnoreCase) ? tn : $"{tn}  ·  {n}";
    }

    public virtual IReadOnlyList<MemberDesc> Members(Type type) => MemberCache.For(type);

    public virtual IReadOnlyList<Type> AttachableScripts() => Array.Empty<Type>();
    public virtual object CreateScript(Type type) => Activator.CreateInstance(type)!;

    public virtual IReadOnlyList<EditorSignal> Signals(SimObject node)
    {
        var list = new List<EditorSignal>();
        foreach (var s in Scripts(node))
        {
            var t = s.Instance.GetType();
            foreach (var ev in t.GetEvents(BindingFlags.Instance | BindingFlags.Public))
            {
                var conns = new List<EditorConnection>();
                var del = FindBackingDelegate(s.Instance, ev.Name);
                if (del != null)
                    foreach (var d in del.GetInvocationList())
                        conns.Add(new EditorConnection(d.Target?.GetType().Name ?? d.Method.DeclaringType?.Name ?? "?", CreationSites.PrettyMethod(d.Method), d.Target));
                list.Add(new EditorSignal(ev.Name, s.Instance, s.Title, Signature(ev.EventHandlerType), conns));
            }
        }
        return list;
    }

    public virtual IEnumerable<(object Target, string Method)> CompatibleMethods(SimObject target, EditorSignal signal) => Array.Empty<(object, string)>();

    public virtual bool Connect(SimObject from, EditorSignal signal, SimObject to, string method, bool deferred, bool oneShot, out string message)
    {
        message = "Connecting signals by name needs the standard project model";
        return false;
    }

    public virtual bool Disconnect(SimObject from, EditorSignal signal, EditorConnection connection) => false;

    protected static Delegate? FindBackingDelegate(object o, string name)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
        {
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (f != null && typeof(Delegate).IsAssignableFrom(f.FieldType))
                return f.GetValue(o) as Delegate;
        }
        return null;
    }

    protected static string Signature(Type? delegateType)
    {
        var inv = delegateType?.GetMethod("Invoke");
        if (inv == null)
            return "()";
        return "(" + string.Join(", ", inv.GetParameters().Select(p => $"{ShortType(p.ParameterType)} {p.Name}")) + ")";
    }

    public static string ShortType(Type t)
    {
        if (t == typeof(float))
            return "float";
        if (t == typeof(int))
            return "int";
        if (t == typeof(bool))
            return "bool";
        if (t == typeof(string))
            return "string";
        if (t == typeof(double))
            return "double";
        if (t == typeof(object))
            return "object";
        if (Nullable.GetUnderlyingType(t) is { } u)
            return ShortType(u) + "?";
        if (t.IsArray)
            return ShortType(t.GetElementType()!) + "[]";
        // a TypeScript array (tsnet compiles T[] to JsArray<T>): shown as written in the script
        if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(BdvEngine.Js.JsArray<>))
            return ShortType(t.GetGenericArguments()[0]) + "[]";
        if (t.IsGenericType)
        {
            var n = t.Name;
            int tick = n.IndexOf('`');
            if (tick > 0)
                n = n[..tick];
            return n + "<" + string.Join(", ", t.GetGenericArguments().Select(ShortType)) + ">";
        }
        return t.Name;
    }

    public virtual IReadOnlyList<string> Groups(SimObject node) => node.Groups.OrderBy(g => g, StringComparer.Ordinal).ToList();
    public virtual bool IsPersistentGroup(SimObject node, string group) => node.PersistentGroups.Contains(group);

    public virtual bool SetGroup(SimObject node, string group, bool member)
    {
        if (member)
            node.AddToGroup(group, persistent: true);
        else
            node.RemoveFromGroup(group);
        return true;
    }

    public virtual string? UniqueName(SimObject node) => node.UniqueNameInOwner ? node.Name : null;

    public virtual SceneInstanceInfo? InstanceOf(SimObject node)
    {
        for (var n = node; n != null; n = n.Parent)
            if (n.SourceKind != AssetKind.None && n.Source != null)
                return new SceneInstanceInfo(n, n.Source, n.SourceKind == AssetKind.Prefab ? "prefab" : "model", ReferenceEquals(n, node));
        return null;
    }

    public virtual bool IsOverridden(SimObject node, object target, MemberDesc member) => false;
    public virtual bool RevertOverride(SimObject node, object target, MemberDesc member) => false;

    public virtual IEnumerable<KeyValuePair<string, object>> Links(SimObject node)
    {
        foreach (var o in EditorLinks.Of(node))
            yield return new(o.GetType().Name, o);
    }

    /// <summary>What the first click on <paramref name="hit"/> selects in a code-first tree: the nearest ancestor that is
    /// an "entity" — an instance root, a node with scripts or links, or an item of a large container (its parent holds
    /// many children, like <c>chars/villager</c>). Clicking again drills down to the mesh you hit.</summary>
    public virtual SimObject PickRoot(SimObject hit)
    {
        SimObject best = hit;
        for (var n = hit; n != null && n.Parent != null; n = n.Parent)
        {
            if (n.Parent.Parent == null && n.Parent.Name is "__root__" or "__overlay__" or "root")
            {
                best = n;
                break;
            }   // top level
            if (n.SourceKind != AssetKind.None || n.SceneInfo?.IsInstance == true || EditorLinks.Of(n).Count > 0
                || n.HasMeta(Inspectables.EntityKey) || n.Behaviors.Count > 0)
            {
                best = n;
                break;
            }
            if (n.Parent.Children.Count >= 6)
            {
                best = n;
                break;
            }
            best = n;
        }
        return best;
    }

    // ── scenes ───────────────────────────────────────────────────────────────

    public virtual string? ScenePath(World world) => world.LoadedScenePath;
    public virtual SimObject? EditedSceneRoot(World world) => world.LoadedSceneRoot;

    public virtual bool SaveScene(World world, string? path, out string message)
    {
        path ??= world.LoadedScenePath;
        if (string.IsNullOrWhiteSpace(path))
        {
            message = "This world was built in code and has no scene file: use Save Scene As.";
            return false;
        }
        try
        {
            var root = path == world.LoadedScenePath ? world.LoadedSceneRoot : null;
            world.SaveScene(path, root);
            message = $"Saved {path}";
            return true;
        }
        catch (Exception e) { message = $"Save failed: {e.Message}"; return false; }
    }

    public virtual SimObject? InstanceScene(World world, string path, SimObject parent, out string message)
    {
        try
        {
            SimObject node;
            if (path.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase))
                node = SceneSerializer.Instantiate(path, world.NextId);
            else if (path.EndsWith(".glb", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".gltf", StringComparison.OrdinalIgnoreCase))
            {
                node = GlbLoader.Load(path, world.NextId);
                node.Source = path;
                node.SourceKind = AssetKind.Model;
            }
            else if (path.EndsWith(".scene.json", StringComparison.OrdinalIgnoreCase))
                node = PackedScene.Load(path).Instantiate(world);
            else
            {
                message = $"Don't know how to instance {Path.GetFileName(path)}";
                return null;
            }
            parent.AddChild(node);
            if (Gfx.Ctx != null)
                node.Load();
            message = $"Instanced {path}";
            return node;
        }
        catch (Exception e) { message = $"Instance failed: {e.Message}"; return null; }
    }

    public virtual void AddOwnedNode(SimObject parent, SimObject node) => parent.AddChild(node);
    public virtual void MarkDirty(SimObject node)
    {
    }
    public virtual bool IsDirty(World world) => false;

    // ── project ──────────────────────────────────────────────────────────────

    public virtual ProjectInfo? Project(string? root)
    {
        if (root == null)
            return null;
        var file = Path.Combine(root, "project.json");
        if (!File.Exists(file))
            return null;
        var info = new ProjectInfo { File = file };
        try
        {
            var j = JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            info.Raw = j as JsonObject;
            if (j is not JsonObject o)
                return info;
            info.Name = Str(o, "name", "title");
            info.MainScene = Str(o, "mainScene", "main_scene", "main");
            if (o["render"] is JsonObject r)
                info.Environment = Str(r, "environment");
            if (Obj(o, "autoloads", "autoload", "singletons") is JsonNode al)
            {
                if (al is JsonObject ao)
                    foreach (var (k, v) in ao)
                        info.Autoloads.Add(new(k, v is JsonObject vo
                            ? Str(vo, "path", "script", "scene", "type") ?? vo.ToJsonString()
                            : v?.ToString() ?? ""));
                else if (al is JsonArray aa)
                    foreach (var v in aa)
                        if (v is JsonObject vo)
                            info.Autoloads.Add(new(
                                Str(vo, "name") ?? "?",
                                Str(vo, "script", "scene", "path", "type") ?? ""));
            }
            if (Obj(o, "input", "inputMap", "input_map", "actions") is JsonObject io)
                foreach (var (k, v) in io)
                    info.InputMap.Add(new(k, v is JsonArray arr ? arr.Select(x => x?.ToString() ?? "").ToArray()
                                            : v is JsonObject vo2 && vo2["bindings"] is JsonArray ka ? ka.Select(x => x?.ToString() ?? "").ToArray()
                                            : new[] { v?.ToString() ?? "" }));
        }
        catch (Exception e) { info.Name = $"(project.json: {e.Message})"; }
        return info;

        static string? Str(JsonObject o, params string[] keys)
        {
            foreach (var k in keys)
                if (o[k] is JsonValue v)
                    return v.ToString();
            return null;
        }
        static JsonNode? Obj(JsonObject o, params string[] keys)
        {
            foreach (var k in keys)
                if (o[k] is { } v)
                    return v;
            return null;
        }
    }

    private static readonly (string Ext, string Kind)[] ResourceKinds =
    {
        (".scene.json", "scene"), (".prefab.json", "prefab"), (".material.json", "material"), (".res.json", "resource"),
        (".env.json", "environment"), (".ui.json", "ui"), (".glb", "model"), (".gltf", "model"), (".png", "texture"), (".jpg", "texture"),
        (".jpeg", "texture"), (".wav", "audio"), (".ogg", "audio"), (".ttf", "font"), (".otf", "font"), (".css", "style"), (".json", "data"),
    };

    public static string? KindOf(string path)
    {
        var lower = path.ToLowerInvariant();
        foreach (var (ext, kind) in ResourceKinds)
            if (lower.EndsWith(ext, StringComparison.Ordinal))
                return kind;
        return null;
    }

    public virtual IEnumerable<ResourceInfo> Resources(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        int n = 0;
        while (stack.Count > 0 && n < 20000)
        {
            var d = stack.Pop();
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(d);
                dirs = Directory.GetDirectories(d);
            }
            catch { continue; }
            foreach (var f in files)
            {
                var k = KindOf(f);
                if (k == null)
                    continue;
                n++;
                long size = 0;
                try
                {
                    size = new FileInfo(f).Length;
                }
                catch { }
                yield return new ResourceInfo(f, k, size);
            }
            foreach (var sub in dirs)
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules" or "shots")
                    continue;
                stack.Push(sub);
            }
        }
    }

    public virtual IReadOnlyList<TemplateInfo> Templates()
        => SceneTemplate.ForRunningGame() is { } scene
            ? [scene, .. EditorTemplates.Defaults]
            : EditorTemplates.Defaults;

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>A public instance field/property by name, or null.</summary>
    protected static object? MemberOf(object o, string name)
    {
        var t = o.GetType();
        try
        {
            var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public);
            if (p != null && p.GetIndexParameters().Length == 0)
                return p.GetValue(o);
            var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public);
            return f?.GetValue(o);
        }
        catch { return null; }
    }
}

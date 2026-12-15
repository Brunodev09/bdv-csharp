using System.Reflection;

namespace BdvEngine;

/// <summary>
/// Marks a plain C# class (not a node, not a script) whose instances the editor's inspector can show and edit —
/// a sim character, a building, a monster's brain. Members shown: its <see cref="ExportAttribute"/> members when it
/// has any (the explicit way), otherwise every public field and property of a supported type (get-only ones read-only).
/// <code>
/// [Inspectable] public sealed class Character { public string Name; public float Hunger; public int HomeId; … }
/// // where the game creates the character's visual:
/// view.Root.SetMeta("entity", character);           // or Inspectables.Link(view.Root, character)
/// </code>
/// The inspector of the node then shows the character's fields under the node's own sections.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = true)]
public sealed class InspectableAttribute : Attribute
{
    /// <summary>Section title (default: the type name).</summary>
    public string? Title
    {
        get; set;
    }
}

/// <summary>Alternative to <see cref="InspectableAttribute"/> for objects that want to name themselves in the
/// inspector or point back at their node.</summary>
public interface IInspectable
{
    /// <summary>Section title, e.g. "Villager #12 (Ada)".</summary>
    string InspectorTitle => GetType().Name;
    /// <summary>The node that shows this object, when it knows it (lets the editor jump from a list to the scene).</summary>
    SimObject? InspectorNode => null;
}

/// <summary>Links between nodes and a game's plain objects, and the member lists the inspector draws for them.</summary>
public static class Inspectables
{
    /// <summary>The <see cref="SimObject.SetMeta"/> key the convention uses.</summary>
    public const string EntityKey = "entity";

    /// <summary>Link a domain object to its visual node (<c>node.SetMeta("entity", obj)</c>).</summary>
    public static void Link(SimObject node, object entity) => node.SetMeta(EntityKey, entity);

    public static bool IsInspectable(Type t) => t.IsDefined(typeof(InspectableAttribute), inherit: true) || typeof(IInspectable).IsAssignableFrom(t);

    /// <summary>The inspectable objects linked to a node through its metadata (the "entity" key first).</summary>
    public static IEnumerable<object> LinkedTo(SimObject node)
    {
        if (node.GetMeta(EntityKey) is { } e && IsInspectable(e.GetType()))
            yield return e;
        foreach (var k in node.MetaKeys)
            if (k != EntityKey && node.GetMeta(k) is { } v && IsInspectable(v.GetType()))
                yield return v;
    }

    /// <summary>Section title for an object.</summary>
    public static string TitleOf(object o)
        => o is IInspectable ii ? ii.InspectorTitle
         : o.GetType().GetCustomAttribute<InspectableAttribute>(true)?.Title ?? o.GetType().Name;

    /// <summary>The node showing <paramref name="entity"/>: its <see cref="IInspectable.InspectorNode"/>, else a search
    /// of the tree for a node whose metadata holds it.</summary>
    public static SimObject? FindNode(object entity, SceneTree? tree = null)
    {
        if (entity is IInspectable { InspectorNode: { } n })
            return n;
        tree ??= SceneTree.Current;
        if (tree == null)
            return null;
        foreach (var node in tree.Root.Descendants())
            foreach (var k in node.MetaKeys)
                if (ReferenceEquals(node.GetMeta(k), entity))
                    return node;
        return null;
    }

    private static readonly Dictionary<Type, ExportInfo[]> _members = new();

    /// <summary>The members the inspector shows for an object of type <paramref name="t"/> (same row type as script
    /// exports, so one inspector draws both).</summary>
    public static IReadOnlyList<ExportInfo> MembersOf(Type t)
    {
        lock (_members)
        {
            if (_members.TryGetValue(t, out var cached))
                return cached;
            var exports = ClassDB.ExportsOf(t);
            ExportInfo[] result;
            if (exports.Count > 0)
                result = exports.ToArray();
            else
            {
                var list = new List<ExportInfo>();
                foreach (var m in t.GetMembers(BindingFlags.Instance | BindingFlags.Public).OrderBy(m => m.MetadataToken))
                {
                    if (m.IsDefined(typeof(HideInInspectorAttribute)))
                        continue;
                    Type? mt;
                    bool ro;
                    switch (m)
                    {
                        case FieldInfo f:
                            mt = f.FieldType;
                            ro = f.IsInitOnly || f.IsLiteral;
                            break;
                        case PropertyInfo p when p.GetIndexParameters().Length == 0 && p.GetMethod?.IsPublic == true:
                            mt = p.PropertyType;
                            ro = p.SetMethod?.IsPublic != true;
                            break;
                        default:
                            continue;
                    }
                    var kind = ExportJson.KindOf(mt, out var el);
                    if (kind == ExportKind.Unsupported)
                        continue;
                    list.Add(new ExportInfo(m, mt, new ExportAttribute(), kind, el) { ReadOnly = ro });
                }
                result = list.ToArray();
            }
            _members[t] = result;
            return result;
        }
    }
}

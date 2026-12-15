using System.Reflection;
using System.Runtime.CompilerServices;

namespace BdvEngine.Editor;

/// <summary>
/// A member as the inspector sees it. Attributes are recognised <b>by name</b>, so any project model's
/// attributes work without the editor referencing them: <c>[Export]</c>/<c>[Export*]</c> (exported),
/// <c>[ExportCategory]</c>/<c>[ExportGroup]</c>/<c>[Category]</c>/<c>[Header]</c> (category),
/// <c>[Tooltip]</c>/<c>[Description]</c>/<c>[ExportTooltip]</c>, <c>[Range]</c>/<c>[ExportRange]</c> (min, max[, step]),
/// <c>[HideInInspector]</c>/<c>[Browsable(false)]</c>, <c>[Inspect]</c> (show even if private).
/// </summary>
public sealed class MemberDesc
{
    public required string Name
    {
        get; init;
    }
    public required Type Type
    {
        get; init;
    }
    public required MemberInfo Member
    {
        get; init;
    }
    public bool CanWrite
    {
        get; init;
    }
    public bool IsField => Member is FieldInfo;
    /// <summary>A property with a compiler backing field (safe to read every frame), or a field.</summary>
    public bool IsPlain
    {
        get; init;
    }
    public bool IsExport
    {
        get; init;
    }
    public bool IsStatic
    {
        get; init;
    }
    public string? Category
    {
        get; init;
    }
    public string? Tooltip
    {
        get; init;
    }
    public float? Min
    {
        get; init;
    }
    public float? Max
    {
        get; init;
    }
    public float? Step
    {
        get; init;
    }
    public string Label { get; init; } = "";
    public int Order
    {
        get; init;
    }
    /// <summary>The member is a reference to a resource (material, texture, mesh, clip, scene/resource path).</summary>
    public string? ResourceKind
    {
        get; init;
    }
    /// <summary>The engine's export row when this member is an <c>[Export]</c> (or an inspectable object's member): values
    /// go through it (coercion, node/resource references), and its kind, enum names, hint and group drive the widget.</summary>
    public ExportInfo? Export
    {
        get; init;
    }
    /// <summary>The file key of an export (what a scene file and instance overrides store it under).</summary>
    public string? Key => Export?.Key;

    private Func<object?, object?>? _get;

    public object? Get(object? target)
    {
        if (Export != null && target != null)
            return Export.GetValue(target);
        if (_get == null)
        {
            _get = Member switch
            {
                FieldInfo f => o => f.GetValue(o),
                PropertyInfo p => o => p.GetValue(o),
                _ => _ => null,
            };
        }
        return _get(target);
    }

    public void Set(object? target, object? value)
    {
        if (Export != null && target != null && !Export.ReadOnly)
        {
            Export.SetValue(target, value);
            return;
        }
        switch (Member)
        {
            case FieldInfo f:
                f.SetValue(target, value);
                break;
            case PropertyInfo p:
                p.SetValue(target, value);
                break;
        }
    }
}

public static class MemberCache
{
    private static readonly Dictionary<Type, IReadOnlyList<MemberDesc>> _cache = new();
    private static readonly Dictionary<Type, IReadOnlyList<MemberDesc>> _static = new();

    /// <summary>Instance members, exported first, then fields, then plain (auto) properties, then computed properties.</summary>
    public static IReadOnlyList<MemberDesc> For(Type t)
    {
        lock (_cache)
        {
            if (_cache.TryGetValue(t, out var l))
                return l;
            l = Build(t, BindingFlags.Instance);
            _cache[t] = l;
            return l;
        }
    }

    /// <summary>Static members of a type (the Data panel's "statics" browser).</summary>
    public static IReadOnlyList<MemberDesc> Statics(Type t)
    {
        lock (_static)
        {
            if (_static.TryGetValue(t, out var l))
                return l;
            l = Build(t, BindingFlags.Static);
            _static[t] = l;
            return l;
        }
    }

    private static IReadOnlyList<MemberDesc> Build(Type t, BindingFlags scope)
    {
        var list = new List<MemberDesc>();
        var names = new HashSet<string>();
        int order = 0;
        // most-derived first so `new` members win; base members after
        for (var bt = t; bt != null && bt != typeof(object) && bt != typeof(ValueType); bt = bt.BaseType)
        {
            foreach (var m in bt.GetMembers(scope | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (m is not (FieldInfo or PropertyInfo))
                    continue;
                if (m.IsDefined(typeof(CompilerGeneratedAttribute), false))
                    continue;
                bool isPublic = m is FieldInfo fi ? fi.IsPublic : ((PropertyInfo)m).GetMethod?.IsPublic == true;
                bool inspect = HasAttr(m, "InspectAttribute") || HasAttr(m, "ExportAttribute") || AttrStartsWith(m, "Export");
                if (!isPublic && !inspect)
                    continue;
                if (HasAttr(m, "HideInInspectorAttribute") || IsBrowsableFalse(m) || HasAttr(m, "ObsoleteAttribute"))
                    continue;
                Type type;
                bool canWrite, plain;
                if (m is FieldInfo f)
                {
                    if (f.IsLiteral)
                        continue;
                    type = f.FieldType;
                    canWrite = !f.IsInitOnly;
                    plain = true;
                }
                else
                {
                    var p = (PropertyInfo)m;
                    if (p.GetIndexParameters().Length > 0 || p.GetMethod == null)
                        continue;
                    type = p.PropertyType;
                    canWrite = p.SetMethod != null && (p.SetMethod.IsPublic || inspect) && !IsInitOnly(p);
                    plain = IsAutoProperty(p);
                }
                if (type.IsPointer || type.IsByRef || type.IsByRefLike)
                    continue;
                if (!names.Add(m.Name))
                    continue;
                var (min, max, step) = RangeOf(m);
                list.Add(new MemberDesc
                {
                    Name = m.Name,
                    Type = type,
                    Member = m,
                    CanWrite = canWrite,
                    IsPlain = plain,
                    IsStatic = scope == BindingFlags.Static,
                    IsExport = HasAttr(m, "ExportAttribute") || AttrStartsWith(m, "Export"),
                    Category = StringArg(m, "ExportCategoryAttribute", "ExportGroupAttribute", "CategoryAttribute", "HeaderAttribute", "InspectAttribute:Category"),
                    Tooltip = StringArg(m, "TooltipAttribute", "DescriptionAttribute", "ExportTooltipAttribute"),
                    Label = StringArg(m, "InspectAttribute:Label") ?? Inspector.Pretty(m.Name),
                    Min = min,
                    Max = max,
                    Step = step,
                    Order = order++,
                    ResourceKind = ResourceKindOf(m, type),
                });
            }
        }
        // exports first, then by declaration (derived class first)
        return list.OrderByDescending(x => x.IsExport).ThenBy(x => x.Order).ToList();
    }

    private static bool IsInitOnly(PropertyInfo p)
        => p.SetMethod?.ReturnParameter.GetRequiredCustomModifiers().Any(t => t.Name == "IsExternalInit") == true;

    private static bool IsAutoProperty(PropertyInfo p)
    {
        var bf = p.DeclaringType?.GetField($"<{p.Name}>k__BackingField", BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic);
        return bf != null;
    }

    internal static bool HasAttr(MemberInfo m, string name)
    {
        foreach (var a in m.CustomAttributes)
        if (a.AttributeType.Name == name)
            return true;
        return false;
    }

    private static bool AttrStartsWith(MemberInfo m, string prefix)
    {
        foreach (var a in m.CustomAttributes)
        if (a.AttributeType.Name.StartsWith(prefix, StringComparison.Ordinal))
            return true;
        return false;
    }

    private static bool IsBrowsableFalse(MemberInfo m)
    {
        foreach (var a in m.CustomAttributes)
            if (a.AttributeType.Name == "BrowsableAttribute" && a.ConstructorArguments.Count == 1 && a.ConstructorArguments[0].Value is false)
                return true;
        return false;
    }

    /// <summary>First string from the named attributes (ctor arg, or "Attr:Property" for a named property).</summary>
    private static string? StringArg(MemberInfo m, params string[] attrs)
    {
        foreach (var spec in attrs)
        {
            var parts = spec.Split(':');
            foreach (var a in m.CustomAttributes)
            {
                if (a.AttributeType.Name != parts[0])
                    continue;
                if (parts.Length == 2)
                {
                    foreach (var na in a.NamedArguments)
                        if (na.MemberName == parts[1] && na.TypedValue.Value is string s1)
                            return s1;
                    continue;
                }
                foreach (var ca in a.ConstructorArguments)
                if (ca.Value is string s)
                    return s;
                foreach (var na in a.NamedArguments)
                if (na.TypedValue.Value is string s2 && na.MemberName is "Name" or "Text" or "Description" or "Category")
                    return s2;
            }
        }
        return null;
    }

    private static (float?, float?, float?) RangeOf(MemberInfo m)
    {
        foreach (var a in m.CustomAttributes)
        {
            var n = a.AttributeType.Name;
            if (n is not ("RangeAttribute" or "ExportRangeAttribute" or "TunableAttribute"))
                continue;
            var nums = a.ConstructorArguments.Select(c => ToF(c.Value)).Where(v => v.HasValue).Select(v => v!.Value).ToList();
            foreach (var na in a.NamedArguments)
            {
                if (na.MemberName is "Minimum" or "Min")
                    nums.Insert(0, ToF(na.TypedValue.Value) ?? 0);
                else if (na.MemberName is "Maximum" or "Max")
                    nums.Add(ToF(na.TypedValue.Value) ?? 1);
            }
            if (nums.Count >= 2)
                return (nums[0], nums[1], nums.Count >= 3 ? nums[2] : null);
        }
        return (null, null, null);
        static float? ToF(object? v) => v switch
        {
            float f => f,
            double d => (float)d,
            int i => i,
            long l => l,
            _ => null
        };
    }

    private static string? ResourceKindOf(MemberInfo m, Type t)
    {
        if (t == typeof(Material))
            return "material";
        if (t == typeof(Texture))
            return "texture";
        if (t == typeof(Mesh))
            return "mesh";
        if (t.Name is "AnimationClip")
            return "clip";
        if (t.Name.EndsWith("Resource", StringComparison.Ordinal))
            return "resource";
        foreach (var a in m.CustomAttributes)
        {
            var n = a.AttributeType.Name;
            if (n.Contains("Resource") || n.Contains("FilePath") || n.Contains("ScenePath"))
                return t == typeof(string) ? "path" : "resource";
        }
        if (t == typeof(string) && (m.Name.EndsWith("Path", StringComparison.Ordinal) || m.Name.EndsWith("Scene", StringComparison.Ordinal)))
            return "path";
        return null;
    }
}

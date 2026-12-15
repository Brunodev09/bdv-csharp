using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// Marks a script's (or a <see cref="Resource"/>'s) field or property as an exported value — Godot's
/// <c>@export</c>: saved in scene/resource files (only when it differs from the code default), shown and edited
/// by the editor's inspector, overridable per scene instance.
/// <code>
/// [Export] public float Speed = 6f;
/// [Export(Min = 0, Max = 10, Step = 0.5f, Group = "Combat", Tooltip = "Hits per second")] public float FireRate = 2;
/// [Export] public EnemyKind Kind = EnemyKind.Grunt;          // enums → dropdown
/// [Export] public EnemyStats? Stats;                          // a resource → "res://resources/grunt.res.json"
/// [Export] public PackedScene? Bullet;                        // a scene to instance → "res://scenes/bullet.scene.json"
/// [Export] public SimObject? Target;                          // a node → path relative to this node, "../Player"
/// [Export] public Player? Hero;                               // a node's script → same, resolved to the script
/// [Export] public List&lt;string&gt; Loot = new();                  // arrays / lists of any of the above
/// </code>
/// Supported: bool, int, float, double, string, enums, Vector2/3/4, Quaternion, Color, node references
/// (<see cref="SimObject"/> or a <see cref="NodeScript"/> type), resources (<see cref="Resource"/> subclasses,
/// <see cref="PackedScene"/>, <see cref="Material"/>), and <c>T[]</c> / <c>List&lt;T&gt;</c> of those.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property)]
public sealed class ExportAttribute : Attribute
{
    /// <summary>Slider bounds; a range is set when <see cref="Max"/> &gt; <see cref="Min"/>.</summary>
    public float Min
    {
        get; set;
    }
    public float Max
    {
        get; set;
    }
    /// <summary>Slider/drag step (0 = continuous).</summary>
    public float Step
    {
        get; set;
    }
    /// <summary>Inspector section ("Movement", "Combat"). Members without one go under the script's name.</summary>
    public string? Group
    {
        get; set;
    }
    /// <summary>Hover help in the inspector.</summary>
    public string? Tooltip
    {
        get; set;
    }
    /// <summary>Free-form editor hint: <c>"multiline"</c>, <c>"file:*.png"</c>, <c>"color"</c> (a Vector3/4 that is a colour).</summary>
    public string? Hint
    {
        get; set;
    }
    public bool HasRange => Max > Min;
}

/// <summary>What kind of value an export holds — decides the inspector widget and the JSON form.</summary>
public enum ExportKind
{
    Bool, Int, Float, Double, String, Enum, Vector2, Vector3, Vector4, Quaternion, Color,
    /// <summary>A node reference (<see cref="SimObject"/> or a <see cref="NodeScript"/> type) — saved as a relative node path.</summary>
    Node,
    /// <summary>A <see cref="Resource"/>, <see cref="PackedScene"/> or <see cref="Material"/> — saved as its <c>res://</c> path.</summary>
    Resource,
    /// <summary><c>T[]</c> or <c>List&lt;T&gt;</c> of another kind (<see cref="ExportInfo.ElementType"/>).</summary>
    Array,
    Unsupported,
}

/// <summary>
/// One exported member of a script or resource type — the editor's inspector row. Get one through
/// <see cref="ClassDB.ExportsOf"/>.
/// </summary>
public sealed class ExportInfo
{
    internal ExportInfo(MemberInfo member, Type type, ExportAttribute attr, ExportKind kind, Type? elementType)
    {
        Member = member;
        Name = member.Name;
        Key = SceneJson.CamelCase(member.Name);
        Type = type;
        Attribute = attr;
        Kind = kind;
        ElementType = elementType;
        Tooltip = attr.Tooltip;
        Group = attr.Group;
        if (attr.HasRange)
        {
            Min = attr.Min;
            Max = attr.Max;
        }
        else if (member.GetCustomAttribute<RangeAttribute>() is { } r)
        {
            Min = r.Min;
            Max = r.Max;
        }
        Step = attr.Step;
        var enumType = kind == ExportKind.Enum ? type : kind == ExportKind.Array && elementType is { IsEnum: true } ? elementType : null;
        if (enumType != null)
        {
            EnumNames = Enum.GetNames(enumType);
            IsFlags = enumType.IsDefined(typeof(FlagsAttribute));
        }
    }

    public MemberInfo Member
    {
        get;
    }
    /// <summary>C# member name (<c>Speed</c>).</summary>
    public string Name
    {
        get;
    }
    /// <summary>Key in scene/resource files (<c>speed</c>).</summary>
    public string Key
    {
        get;
    }
    public Type Type
    {
        get;
    }
    public ExportKind Kind
    {
        get;
    }
    /// <summary>Element type for <see cref="ExportKind.Array"/>.</summary>
    public Type? ElementType
    {
        get;
    }
    public ExportAttribute Attribute
    {
        get;
    }
    public float? Min
    {
        get;
    }
    public float? Max
    {
        get;
    }
    public float Step
    {
        get;
    }
    public string? Group
    {
        get;
    }
    public string? Tooltip
    {
        get;
    }
    /// <summary>Enum member names (dropdown) for enum exports.</summary>
    public string[]? EnumNames
    {
        get;
    }
    public bool IsFlags
    {
        get;
    }
    /// <summary>The value a freshly constructed instance has (what a save leaves out).</summary>
    public object? Default
    {
        get; internal set;
    }
    /// <summary>Shown but not editable (an inspectable object's get-only property or readonly field).</summary>
    public bool ReadOnly
    {
        get; internal set;
    }

    public object? GetValue(object target) => Member switch
    {
        FieldInfo f => f.GetValue(target),
        PropertyInfo p => p.GetValue(target),
        _ => null,
    };

    public void SetValue(object target, object? value)
    {
        if (ReadOnly)
            throw new InvalidOperationException($"{Name} is read-only");
        value = ExportJson.Coerce(value, Type);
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

    /// <summary>True when <paramref name="target"/>'s value equals <see cref="Default"/> (so a save omits it).</summary>
    public bool IsDefault(object target) => ExportJson.ValuesEqual(GetValue(target), Default);

    /// <summary>The value as it would appear in a file (node references relative to <paramref name="from"/>) — for
    /// tools and the HTTP API.</summary>
    public JsonNode? GetJson(object target, SimObject? from = null) => ExportJson.ToJson(GetValue(target), Type, from);

    /// <summary>Set from file-form JSON (<c>6.5</c>, <c>"Big"</c>, <c>"#FF8800"</c>, <c>{"x":1,"y":2,"z":3}</c>,
    /// <c>"res://…"</c>, a node path resolved from <paramref name="from"/>).</summary>
    public void SetJson(object target, JsonNode? json, SimObject? from = null)
    {
        string? nodePath = null;
        var v = ExportJson.FromJson(json, Type, GetValue(target), p => nodePath = p);
        if (nodePath != null && from != null && Kind == ExportKind.Node)
            v = ExportJson.ResolveNode(from, nodePath, Type);
        SetValue(target, v);
    }

    /// <summary>Reset to <see cref="Default"/>.</summary>
    public void Reset(object target) => SetValue(target, Default);

    public override string ToString() => $"{Name}: {Type.Name} ({Kind})";
}

/// <summary>JSON form of exported values — the one encoder behind scene files, resource files and overrides.</summary>
public static class ExportJson
{
    /// <summary>Classify a CLR type as an export kind (and its element type for arrays).</summary>
    public static ExportKind KindOf(Type t, out Type? elementType)
    {
        elementType = null;
        var u = Nullable.GetUnderlyingType(t) ?? t;
        if (u == typeof(bool))
            return ExportKind.Bool;
        if (u == typeof(int) || u == typeof(long) || u == typeof(short) || u == typeof(byte))
            return ExportKind.Int;
        if (u == typeof(float))
            return ExportKind.Float;
        if (u == typeof(double))
            return ExportKind.Double;
        if (u == typeof(string))
            return ExportKind.String;
        if (u.IsEnum)
            return ExportKind.Enum;
        if (u == typeof(Vector2))
            return ExportKind.Vector2;
        if (u == typeof(Vector3))
            return ExportKind.Vector3;
        if (u == typeof(Vector4))
            return ExportKind.Vector4;
        if (u == typeof(Quaternion))
            return ExportKind.Quaternion;
        if (u == typeof(Color))
            return ExportKind.Color;
        if (u == typeof(SimObject) || typeof(NodeScript).IsAssignableFrom(u))
            return ExportKind.Node;
        if (typeof(Resource).IsAssignableFrom(u) || u == typeof(Material))
            return ExportKind.Resource;
        // (BdvEngine.Js.JsArray<T>: the arrays of TypeScript scripts, docs/TSNET.md "Script projects")
        Type? el = u.IsArray ? u.GetElementType()
                 : u.IsGenericType && (u.GetGenericTypeDefinition() == typeof(List<>) || u.GetGenericTypeDefinition() == WebHooks.JsArrayDefinition) ? u.GetGenericArguments()[0] : null;
        if (el != null && KindOf(el, out _) is not (ExportKind.Array or ExportKind.Unsupported))
        {
            elementType = el;
            return ExportKind.Array;
        }
        return ExportKind.Unsupported;
    }

    /// <summary>Value equality the way a save sees it: sequences element-wise, resources by identity.</summary>
    public static bool ValuesEqual(object? a, object? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a == null || b == null)
        {
            // an empty list equals "no list" for save purposes
            return (a ?? b) is ICollection { Count: 0 };
        }
        if (a is string || b is string)
            return Equals(a, b);
        if (a is IEnumerable ea && b is IEnumerable eb && a is not Resource)
            return ea.Cast<object?>().SequenceEqual(eb.Cast<object?>(), EqualityComparer<object?>.Default);
        return Equals(a, b);
    }

    /// <summary>Convert a loosely typed value (from a tool: double for float, string for enum, List for array)
    /// to <paramref name="type"/>. Values already of the type pass through.</summary>
    public static object? Coerce(object? value, Type type)
    {
        if (value == null)
            return null;
        var u = Nullable.GetUnderlyingType(type) ?? type;
        if (u.IsInstanceOfType(value))
            return value;
        try
        {
            if (u.IsEnum)
                return value is string s ? Enum.Parse(u, s, ignoreCase: true) : Enum.ToObject(u, value);
            if (u == typeof(string))
                return value.ToString();
            if (value is IConvertible && (u.IsPrimitive || u == typeof(decimal)))
                return Convert.ChangeType(value, u, CultureInfo.InvariantCulture);
            if (value is JsonNode jn)
                return FromJson(jn, type, null, null);
            if (value is string path && KindOf(type, out _) == ExportKind.Resource)
                return u == typeof(Material) ? Resources.LoadMaterial(path) : Resources.Load(path, u);
            if (KindOf(type, out var el) == ExportKind.Array && value is IEnumerable seq)
            {
                var items = seq.Cast<object?>().Select(x => Coerce(x, el!)).ToList();
                return MakeSequence(type, el!, items);
            }
        }
        catch { /* fall through */ }
        return value;
    }

    internal static object MakeSequence(Type type, Type el, List<object?> items)
    {
        if (type.IsArray)
        {
            var arr = Array.CreateInstance(el, items.Count);
            for (int i = 0; i < items.Count; i++)
                arr.SetValue(items[i], i);
            return arr;
        }
        var made = Activator.CreateInstance(type)!;
        if (made is IList list)
        {
            foreach (var it in items)
                list.Add(it);
            return list;
        }
        // ICollection<T> only (a TypeScript script's JsArray<T>)
        var add = typeof(ICollection<>).MakeGenericType(el).GetMethod("Add")!;
        foreach (var it in items)
            add.Invoke(made, new[] { it });
        return made;
    }

    // ── write ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>The JSON for a value. <paramref name="from"/> is the node holding the value (node references are
    /// written relative to it). Returns null for null / unsupported values.</summary>
    public static JsonNode? ToJson(object? value, Type type, SimObject? from)
    {
        if (value == null)
            return null;
        switch (value)
        {
            case bool b:
                return JsonValue.Create(b);
            case int i:
                return JsonValue.Create(i);
            case long l:
                return JsonValue.Create(l);
            case short sh:
                return JsonValue.Create(sh);
            case byte by:
                return JsonValue.Create(by);
            case float f:
                return JsonValue.Create(f);
            case double d:
                return JsonValue.Create(d);
            case string s:
                return JsonValue.Create(s);
            case Enum e:
                return JsonValue.Create(e.ToString());
            case Vector2 v2:
                return new JsonObject { ["x"] = v2.X, ["y"] = v2.Y };
            case Vector3 v3:
                return new JsonObject { ["x"] = v3.X, ["y"] = v3.Y, ["z"] = v3.Z };
            case Vector4 v4:
                return new JsonObject { ["x"] = v4.X, ["y"] = v4.Y, ["z"] = v4.Z, ["w"] = v4.W };
            case Quaternion q:
                return new JsonObject { ["x"] = q.X, ["y"] = q.Y, ["z"] = q.Z, ["w"] = q.W };
            case Color c:
                return JsonValue.Create(SceneJson.ToHex(c));
            case SimObject n:
                return from == null ? null : JsonValue.Create(NodeRefPath(from, n));
            case NodeScript ns:
                return from == null || !ns.IsAttached ? null : JsonValue.Create(NodeRefPath(from, ns.Node));
            case Material m:
                return JsonValue.Create(m.Name);
            case Resource r:
                if (r.ResourcePath != null)
                    return JsonValue.Create(r.ResourcePath);
                return ResourceJson.WriteInline(r, from);
        }
        if (KindOf(type, out var el) == ExportKind.Array && value is IEnumerable seq)
        {
            var arr = new JsonArray();
            foreach (var item in seq)
                arr.Add(ToJson(item, el!, from));
            return arr;
        }
        return null;
    }

    /// <summary>A node reference as a file stores it: relative to <paramref name="from"/> when the target is in the
    /// same scene file (or below <paramref name="from"/>), absolute (<c>/root/Game</c>) when it is outside — an
    /// autoload, another scene — so the reference survives the scene being instanced somewhere else.</summary>
    public static string NodeRefPath(SimObject from, SimObject target)
    {
        var root = SceneFiles.SceneRootOf(from) ?? from;
        for (var n = target; n != null; n = n.Parent)
            if (ReferenceEquals(n, root) || ReferenceEquals(n, from))
                return from.GetPathTo(target) ?? target.GetPath();
        return target.IsInsideTree ? target.GetPath() : from.GetPathTo(target) ?? target.GetPath();
    }

    // ── read ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>Read a value of <paramref name="type"/> from JSON. Node references can't be resolved before the
    /// tree exists: they are handed to <paramref name="deferNode"/> (path) and the current value is kept.
    /// Malformed values keep <paramref name="current"/>.</summary>
    public static object? FromJson(JsonNode? json, Type type, object? current, Action<string>? deferNode)
    {
        if (json == null)
            return Nullable.GetUnderlyingType(type) != null || !type.IsValueType ? null : current;
        var kind = KindOf(type, out var el);
        var u = Nullable.GetUnderlyingType(type) ?? type;
        try
        {
            switch (kind)
            {
                case ExportKind.Bool:
                    return JsonNum.Bool(json);
                case ExportKind.Int:
                    return Convert.ChangeType(Math.Round(JsonNum.D(json)), u, CultureInfo.InvariantCulture);
                case ExportKind.Float:
                    return (float)JsonNum.D(json);
                case ExportKind.Double:
                    return JsonNum.D(json);
                case ExportKind.String:
                    return json is JsonValue sv && sv.TryGetValue<string>(out var str) ? str : json.ToJsonString();
                case ExportKind.Enum:
                    if (json is JsonValue ev && ev.TryGetValue<string>(out var es))
                        return Enum.Parse(u, es, ignoreCase: true);
                    return Enum.ToObject(u, (int)JsonNum.D(json));
                case ExportKind.Vector2:
                    {
                        var f = Floats(json, 2, current is Vector2 c ? new[] { c.X, c.Y } : null);
                        return new Vector2(f[0], f[1]);
                    }
                case ExportKind.Vector3:
                    {
                        if (json is JsonValue hv && hv.TryGetValue<string>(out var hex))   // "#RRGGBB" for colour-ish Vector3s
                        {
                            var col = SceneJson.ParseColorString(hex, Color.White);
                            return new Vector3(col.RFloat, col.GFloat, col.BFloat);
                        }
                        var f = Floats(json, 3, current is Vector3 c ? new[] { c.X, c.Y, c.Z } : null);
                        return new Vector3(f[0], f[1], f[2]);
                    }
                case ExportKind.Vector4:
                    {
                        if (json is JsonValue hv && hv.TryGetValue<string>(out var hex))
                        {
                            var col = SceneJson.ParseColorString(hex, Color.White);
                            return new Vector4(col.RFloat, col.GFloat, col.BFloat, col.A / 255f);
                        }
                        var f = Floats(json, 4, current is Vector4 c ? new[] { c.X, c.Y, c.Z, c.W } : null);
                        return new Vector4(f[0], f[1], f[2], f[3]);
                    }
                case ExportKind.Quaternion:
                    {
                        var f = Floats(json, 4, new[] { 0f, 0f, 0f, 1f });
                        return new Quaternion(f[0], f[1], f[2], f[3]);
                    }
                case ExportKind.Color:
                    if (json is JsonValue cv && cv.TryGetValue<string>(out var cs))
                        return SceneJson.ParseColorString(cs, current is Color cc ? cc : Color.White);
                    if (json is JsonArray ca)
                    {
                        var f = ca.Select(x => (float)JsonNum.D(x!)).ToArray();
                        return Color.FromFloats(f[0], f[1], f[2], f.Length > 3 ? f[3] : 1f);
                    }
                    return current;
                case ExportKind.Node:
                    if (json is JsonValue nv && nv.TryGetValue<string>(out var path) && !string.IsNullOrEmpty(path))
                        deferNode?.Invoke(path);
                    return current;
                case ExportKind.Resource:
                    if (json is JsonValue rv && rv.TryGetValue<string>(out var rpath))
                    {
                        if (string.IsNullOrEmpty(rpath))
                            return null;
                        if (u == typeof(Material))
                            return Resources.LoadMaterial(rpath);
                        return Resources.Load(rpath, u);
                    }
                    if (json is JsonObject ro)
                        return ResourceJson.ReadInline(ro, u);
                    return current;
                case ExportKind.Array:
                    if (json is not JsonArray ja)
                        return current;
                    var items = new List<object?>();
                    int idx = 0;
                    foreach (var item in ja)
                    {
                        int at = idx++;
                        items.Add(FromJson(item, el!, null, deferNode == null ? null : p => deferNode($"{at}:{p}")));
                    }
                    return MakeSequence(u, el!, items);
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[export] can't read {json.ToJsonString()} as {u.Name}: {e.Message}");
        }
        return current;
    }

    private static float[] Floats(JsonNode json, int n, float[]? fallback)
    {
        var r = new float[n];
        if (fallback != null)
            Array.Copy(fallback, r, Math.Min(n, fallback.Length));
        string[] keys = { "x", "y", "z", "w" };
        if (json is JsonArray a)
            for (int i = 0; i < n && i < a.Count; i++)
                r[i] = (float)JsonNum.D(a[i]!);
        else if (json is JsonObject o)
            for (int i = 0; i < n; i++)
            if (o[keys[i]] is { } v)
                r[i] = (float)JsonNum.D(v);
        return r;
    }

    /// <summary>Resolve a node reference string for an export of <paramref name="type"/> from <paramref name="from"/>.</summary>
    public static object? ResolveNode(SimObject from, string path, Type type)
    {
        var n = from.GetNodeOrNull(path);
        if (n == null)
            return null;
        var u = Nullable.GetUnderlyingType(type) ?? type;
        if (u == typeof(SimObject))
            return n;
        foreach (var s in n.Scripts)
        if (u.IsInstanceOfType(s))
            return s;
        return null;
    }
}


using System.Collections;
using System.Reflection;
using System.Text.Json.Serialization;

namespace BdvEngine.Editor;

/// <summary>What the editor knows about one field / column: kind, the C# member behind it, ranges, choices.</summary>
internal sealed class FieldSchema
{
    public required string Name;
    public string Kind = "any";              // number integer bool string enum object array map any
    public Type? Clr;                        // the C# type the game reads it into
    public MemberInfo? Member;               // the C# property/field (for docs and "go to definition")
    public double? Min, Max, Step;           // declared range (attributes / exports)
    public double? SeenMin, SeenMax;         // observed in the data
    public string[]? Choices;                // enum names / known ids / the column's distinct values
    public bool ChoicesExclusive;            // only these are valid (C# enum)
    public string? ChoicesFrom;              // "enum Element", "ids of ARCHETYPE_LIST", "values in this column"
    public string? Tooltip;
    public FieldSchema? Element;             // arrays / maps
    public Dictionary<string, FieldSchema>? Props;   // objects (JSON name → field)
    public List<string>? Order;              // property order (C# declaration, then JSON)
    public bool Required;

    public string TypeLabel => Clr != null ? DataSchemas.Pretty(Clr) : Kind;
}

/// <summary>
/// Schemas for data files. When the running game deserialises a file into C# classes, the schema comes from those
/// classes by reflection: the type whose JSON property names cover the file's top-level keys (Netherreign's
/// <c>GameData.PowersFile</c> for <c>powers.json</c>), followed member by member (<c>List&lt;PowerDef&gt;</c> →
/// <c>PowerDef.Levels</c> → <c>PowerLevelStats.Mana</c>), honouring <c>[JsonPropertyName]</c> and camelCase. A standard
/// project's <c>.res.json</c> uses its <see cref="Resource"/> class's exports (ranges, enums, tooltips). Everything
/// else, and every key the classes don't declare, is inferred from the JSON (types, observed ranges, distinct values).
/// Known id lists (other tables' ids in the same folder) become choices for matching columns.
/// </summary>
internal static class DataSchemas
{
    public static string Pretty(Type t)
    {
        if (Nullable.GetUnderlyingType(t) is { } u)
            return Pretty(u) + "?";
        if (t.IsArray)
            return Pretty(t.GetElementType()!) + "[]";
        if (!t.IsGenericType)
            return t.Name switch
            {
                "Single" => "float",
                "Double" => "double",
                "Int32" => "int",
                "Int64" => "long",
                "Boolean" => "bool",
                "String" => "string",
                "UInt32" => "uint",
                _ => t.Name
            };
        var n = t.Name[..t.Name.IndexOf('`')];
        return $"{n}<{string.Join(", ", t.GetGenericArguments().Select(Pretty))}>";
    }

    /// <summary>The JSON name a member is read from (JsonPropertyName, else camelCase), matched case-insensitively.</summary>
    public static string JsonName(MemberInfo m)
    {
        var attr = m.GetCustomAttributes(true).FirstOrDefault(a => a.GetType().Name == "JsonPropertyNameAttribute");
        if (attr?.GetType().GetProperty("Name")?.GetValue(attr) is string s)
            return s;
        var n = m.Name;
        return n.Length > 0 ? char.ToLowerInvariant(n[0]) + n[1..] : n;
    }

    public static IEnumerable<(string Json, MemberInfo Member, Type Type)> Members(Type t)
    {
        const BindingFlags F = BindingFlags.Public | BindingFlags.Instance;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in t.GetProperties(F))
        {
            if (p.GetIndexParameters().Length > 0 || !p.CanRead || p.GetCustomAttributes(true).Any(a => a.GetType().Name == "JsonIgnoreAttribute"))
                continue;
            if (!p.CanWrite && !IsCollection(p.PropertyType))
                continue;
            var j = JsonName(p);
            if (seen.Add(j))
                yield return (j, p, p.PropertyType);
        }
        foreach (var f in t.GetFields(F))
        {
            if (f.IsInitOnly && !IsCollection(f.FieldType) || f.GetCustomAttributes(true).Any(a => a.GetType().Name == "JsonIgnoreAttribute"))
                continue;
            var j = JsonName(f);
            if (seen.Add(j))
                yield return (j, f, f.FieldType);
        }
    }

    private static bool IsCollection(Type t) => t != typeof(string) && typeof(IEnumerable).IsAssignableFrom(t);

    private static bool HasConverter(Type t)
    {
        try
        {
            return t.GetCustomAttributes(true).Any(a => a.GetType().Name == "JsonConverterAttribute");
        }
        catch { return false; }
    }

    public static Type? ElementType(Type t)
    {
        if (t.IsArray)
            return t.GetElementType();
        if (t.IsGenericType)
        {
            var g = t.GetGenericTypeDefinition();
            var args = t.GetGenericArguments();
            if (args.Length == 1 && (g == typeof(List<>) || g == typeof(IList<>) || g == typeof(IReadOnlyList<>) || g == typeof(HashSet<>) || g == typeof(IEnumerable<>) || g == typeof(ICollection<>)))
                return args[0];
            if (args.Length == 2 && args[0] == typeof(string) && (g == typeof(Dictionary<,>) || g == typeof(IDictionary<,>) || g == typeof(IReadOnlyDictionary<,>) || g == typeof(SortedDictionary<,>)))
                return args[1];
        }
        return null;
    }

    public static bool IsMap(Type t) => t.IsGenericType && t.GetGenericArguments().Length == 2 && typeof(IDictionary).IsAssignableFrom(t);

    /// <summary>A schema from a C# type (depth-limited; recursive types stop).</summary>
    public static FieldSchema FromType(string name, Type t, MemberInfo? member = null, int depth = 0)
    {
        var u = Nullable.GetUnderlyingType(t) ?? t;
        var f = new FieldSchema { Name = name, Clr = t, Member = member };
        ReadAttributes(f, member);
        // a custom converter decides the JSON shape ([x, y] for a struct, a string for a class…): type it from the data
        if (HasConverter(u) || member != null && member.GetCustomAttributes(true).Any(a => a.GetType().Name == "JsonConverterAttribute")
            || u.Namespace is "System.Numerics" || u == typeof(Color) || u == typeof(object) || u == typeof(System.Text.Json.JsonElement) || typeof(System.Text.Json.Nodes.JsonNode).IsAssignableFrom(u))
            return f;   // Kind "any": Infer fills it from the JSON
        if (u == typeof(bool))
            f.Kind = "bool";
        else if (u == typeof(string))
            f.Kind = "string";
        else if (u.IsEnum)
        {
            f.Kind = "enum";
            f.Choices = Enum.GetNames(u);
            f.ChoicesExclusive = true;
            f.ChoicesFrom = $"enum {u.Name}";
        }
        else if (u == typeof(float) || u == typeof(double) || u == typeof(decimal))
            f.Kind = "number";
        else if (u == typeof(int) || u == typeof(long) || u == typeof(short) || u == typeof(byte) || u == typeof(uint) || u == typeof(ulong) || u == typeof(ushort) || u == typeof(sbyte))
            f.Kind = "integer";
        else if (ElementType(u) is { } el)
        {
            f.Kind = IsMap(u) ? "map" : "array";
            if (depth < 8)
                f.Element = FromType("item", el, null, depth + 1);
        }
        else if (u.IsClass || u.IsValueType && !u.IsPrimitive)
        {
            f.Kind = "object";
            if (depth < 8 && u != typeof(object) && u.Namespace?.StartsWith("System", StringComparison.Ordinal) != true)
            {
                f.Props = new Dictionary<string, FieldSchema>(StringComparer.OrdinalIgnoreCase);
                f.Order = new List<string>();
                foreach (var (j, m, mt) in Members(u))
                {
                    f.Props[j] = FromType(j, mt, m, depth + 1);
                    f.Order.Add(j);
                }
            }
        }
        return f;
    }

    private static void ReadAttributes(FieldSchema f, MemberInfo? m)
    {
        if (m == null)
            return;
        foreach (var a in m.GetCustomAttributes(true))
        {
            var at = a.GetType();
            switch (at.Name)
            {
                case "RangeAttribute" or "ExportRangeAttribute":
                    f.Min = Num(at, a, "Min", "Minimum");
                    f.Max = Num(at, a, "Max", "Maximum");
                    f.Step = Num(at, a, "Step");
                    break;
                case "ExportAttribute":
                    var mn = Num(at, a, "Min");
                    var mx = Num(at, a, "Max");
                    if (mn is { } x && !double.IsNaN(x) && x != float.MinValue)
                        f.Min = x;
                    if (mx is { } y && !double.IsNaN(y) && y != float.MaxValue)
                        f.Max = y;
                    f.Tooltip ??= at.GetProperty("Tooltip")?.GetValue(a) as string;
                    break;
                case "TooltipAttribute" or "DescriptionAttribute":
                    f.Tooltip ??= (at.GetProperty("Text") ?? at.GetProperty("Description") ?? at.GetProperty("Tooltip"))?.GetValue(a) as string;
                    break;
                case "RequiredAttribute" or "JsonRequiredAttribute":
                    f.Required = true;
                    break;
            }
        }
        static double? Num(Type t, object a, params string[] names)
        {
            foreach (var n in names)
                if (t.GetProperty(n)?.GetValue(a) is { } v)
                    try
                    {
                        var d = Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture);
                        if (!double.IsNaN(d))
                            return d;
                    }
                    catch { }
            return null;
        }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  matching a file to the game's classes
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>The game type that best covers a JSON object's keys (≥ 60 % of them, at least two), or null.</summary>
    public static (Type Type, double Score)? MatchType(IEnumerable<Type> candidates, IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
            return null;
        (Type, double)? best = null;
        foreach (var t in candidates)
        {
            if (t.IsGenericTypeDefinition || t.IsAbstract && t.IsSealed || t.IsInterface || t.IsEnum || t.IsPrimitive)
                continue;
            List<string> names;
            try
            {
                names = Members(t).Select(m => m.Json).ToList();
            }
            catch { continue; }
            if (names.Count < 1)
                continue;
            int hit = keys.Count(k => names.Contains(k, StringComparer.OrdinalIgnoreCase));
            if (hit < Math.Min(2, keys.Count))
                continue;
            double cover = hit / (double)keys.Count;
            double precision = hit / (double)names.Count;
            double score = cover * 0.75 + precision * 0.25;
            if (cover < 0.6)
                continue;
            if (best == null || score > best.Value.Item2)
                best = (t, score);
        }
        return best;
    }

    /// <summary>Augment (or build) a schema from the JSON values: kinds, observed ranges, distinct strings.</summary>
    public static FieldSchema Infer(string name, JNode node, FieldSchema? declared, int depth = 0)
    {
        var f = declared ?? new FieldSchema { Name = name };
        // an inferred field whose values have different kinds (tuples like ["deer", 4, 1, 3]) is "mixed": not checked
        if (f.Clr == null && f.Kind is not ("any" or "mixed"))
        {
            var natural = node.Kind switch
            {
                JKind.Number => "number",
                JKind.String => "string",
                JKind.True or JKind.False => "bool",
                JKind.Array => "array",
                JKind.Object => f.Kind == "map" ? "map" : "object",
                _ => f.Kind,
            };
            bool same = natural == f.Kind || natural == "number" && f.Kind == "integer";
            if (!same && node.Kind != JKind.Null)
            {
                f.Kind = "mixed";
                f.Choices = null;
            }
        }
        if (f.Kind == "mixed")
            return f;
        switch (node.Kind)
        {
            case JKind.Number:
                if (f.Kind == "any")
                    f.Kind = node.Raw != null && !node.Raw.Contains('.') && !node.Raw.Contains('e') && !node.Raw.Contains('E') ? "integer" : "number";
                f.SeenMin = Math.Min(f.SeenMin ?? double.MaxValue, node.Num);
                f.SeenMax = Math.Max(f.SeenMax ?? double.MinValue, node.Num);
                if (f.Kind == "integer" && node.Raw?.Contains('.') == true && f.Clr == null)
                    f.Kind = "number";
                break;
            case JKind.True or JKind.False:
                if (f.Kind == "any")
                    f.Kind = "bool";
                break;
            case JKind.String:
                if (f.Kind == "any")
                    f.Kind = "string";
                break;
            case JKind.Array:
                if (f.Kind == "any")
                    f.Kind = "array";
                if (depth < 10)
                {
                    foreach (var it in node.Items!.Take(400))
                        f.Element = Infer("item", it, f.Element, depth + 1);
                }
                break;
            case JKind.Object:
                if (f.Kind == "any")
                    f.Kind = node.Props!.Count > 0 && LooksLikeMap(node) ? "map" : "object";
                if (depth >= 10)
                    break;
                if (f.Kind == "map")
                {
                    foreach (var p in node.Props!.Take(400))
                        f.Element = Infer("value", p.Value, f.Element, depth + 1);
                }
                else
                {
                    f.Props ??= new Dictionary<string, FieldSchema>(StringComparer.OrdinalIgnoreCase);
                    f.Order ??= new List<string>();
                    foreach (var p in node.Props!)
                    {
                        f.Props.TryGetValue(p.Key, out var ex);
                        var child = Infer(p.Key, p.Value, ex, depth + 1);
                        if (ex == null)
                        {
                            f.Props[p.Key] = child;
                            f.Order.Add(p.Key);
                        }
                    }
                }
                break;
        }
        return f;
    }

    /// <summary>An object whose values all have the same shape and whose keys look like ids → a table keyed by id.</summary>
    private static bool LooksLikeMap(JNode o)
    {
        var props = o.Props!;
        if (props.Count < 3)
            return false;
        var kinds = props.Select(p => p.Value.Kind).Distinct().ToList();
        if (kinds.Count != 1)
            return false;
        if (kinds[0] == JKind.Object)
        {
            var first = props[0].Value.Props!.Select(x => x.Key).ToHashSet();
            return props.All(p => p.Value.Props!.Count(x => first.Contains(x.Key)) >= Math.Max(1, first.Count / 2));
        }
        return props.All(p => p.Key.All(c => char.IsLower(c) || char.IsDigit(c) || c == '_'));
    }

    /// <summary>For a string column: distinct values when they repeat (a small vocabulary) → suggested choices.</summary>
    public static void ColumnChoices(FieldSchema f, IEnumerable<JNode?> values)
    {
        if (f.Kind != "string" || f.Choices != null)
            return;
        var list = values.Where(v => v is { Kind: JKind.String }).Select(v => v!.Str!).ToList();
        if (list.Count < 4)
            return;
        var distinct = list.Distinct().ToList();
        if (distinct.Count <= 24 && distinct.Count * 2 <= list.Count && distinct.All(d => d.Length <= 40))
        {
            f.Choices = distinct.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            f.ChoicesFrom = "values used in this column";
        }
    }
}

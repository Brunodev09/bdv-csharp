using System.Globalization;

namespace BdvEngine.Editor;

internal readonly record struct DataProblem(string Path, bool Error, string Message);

/// <summary>Checks a data file against its schema: value kinds, declared ranges, enum names, known ids of sibling
/// tables, duplicate ids in a table, required members.</summary>
internal static class DataValidation
{
    public static List<DataProblem> Check(DataFile f, int max = 500)
    {
        var list = new List<DataProblem>();
        if (f.Error != null)
        {
            list.Add(new DataProblem("", true, f.Error));
            return list;
        }
        if (f.Doc == null)
            return list;
        Walk(f, f.Doc.Root, f.Schema, new List<JSeg>(), list, max, null);
        return list;
    }

    /// <summary>Problems for one value (the grid colours its cell).</summary>
    public static (bool Error, string Message)? CheckValue(DataFile f, JNode v, FieldSchema? s, string? column)
    {
        if (s == null)
            return null;
        switch (s.Kind)
        {
            case "number" or "integer":
                if (v.Kind != JKind.Number)
                    return v.Kind == JKind.Null && s.Clr != null && Nullable.GetUnderlyingType(s.Clr) != null ? null : (true, $"expected a number, found {Describe(v)}");
                if (s.Kind == "integer" && s.Clr != null && Math.Abs(v.Num - Math.Round(v.Num)) > 1e-9)
                    return (true, $"{s.TypeLabel} must be a whole number");
                if (s.Min is { } mn && v.Num < mn - 1e-9)
                    return (true, $"below the minimum {mn.ToString(CultureInfo.InvariantCulture)}");
                if (s.Max is { } mx && v.Num > mx + 1e-9)
                    return (true, $"above the maximum {mx.ToString(CultureInfo.InvariantCulture)}");
                if (s.Min == null && v.Num < 0 && s.SeenMin is >= 0)
                    return null;
                return null;
            case "bool":
                return v.Kind is JKind.True or JKind.False ? null : (true, $"expected true/false, found {Describe(v)}");
            case "enum":
                if (v.Kind == JKind.Number && s.Clr != null)
                    return null;   // numeric enums are fine for System.Text.Json
                if (v.Kind != JKind.String)
                    return (true, $"expected one of {string.Join(", ", s.Choices ?? Array.Empty<string>())}");
                if (s.Choices != null && !s.Choices.Contains(v.Str!, StringComparer.OrdinalIgnoreCase))
                    return (true, $"'{v.Str}' is not a {s.ChoicesFrom}");
                return null;
            case "string":
                if (v.Kind != JKind.String)
                    return v.Kind == JKind.Null ? null : (true, $"expected text, found {Describe(v)}");
                // a typo detector: values the column uses repeatedly ('common' next to archetype ids) are fine
                if (column != null && f.IdsFor(column) is { } ids && ids.Ids.Count > 2 && !ids.Ids.Contains(v.Str!) && v.Str!.Length > 0 && !v.Str.Contains(' ')
                    && !(s.Choices?.Contains(v.Str) ?? false))
                    return (false, $"'{v.Str}' is not an id of {ids.Table}");
                return null;
            case "array" or "map":
                return v.Kind == (s.Kind == "array" ? JKind.Array : JKind.Object) || v.Kind == JKind.Null ? null : (true, $"expected {(s.Kind == "array" ? "a list" : "an object")}, found {Describe(v)}");
            case "object":
                return v.Kind is JKind.Object or JKind.Null ? null : (true, $"expected an object, found {Describe(v)}");
        }
        return null;
    }

    private static string Describe(JNode v) => v.Kind switch
    {
        JKind.String => $"text \"{v.Summary(20)}\"",
        JKind.Number => $"number {v.Raw}",
        JKind.True or JKind.False => "a bool",
        JKind.Null => "null",
        JKind.Array => "a list",
        _ => "an object",
    };

    private static void Walk(DataFile f, JNode n, FieldSchema? s, List<JSeg> path, List<DataProblem> list, int max, string? column)
    {
        if (list.Count >= max || s == null)
            return;
        if (CheckValue(f, n, s, column) is { } bad)
            list.Add(new DataProblem(JsonDoc.DisplayPath(n), bad.Error, bad.Message));
        switch (n.Kind)
        {
            case JKind.Array when s.Element != null:
                {
                    var ids = new HashSet<string>();
                    for (int i = 0; i < n.Items!.Count; i++)
                    {
                        var it = n.Items[i];
                        if (it.Id is { } id && !ids.Add(id))
                            list.Add(new DataProblem(JsonDoc.DisplayPath(it), false, $"duplicate id '{id}' (a lookup by id finds only one of them)"));
                        Walk(f, it, s.Element, path, list, max, column);
                    }
                    break;
                }
            case JKind.Object when s.Kind == "map" && s.Element != null:
                foreach (var p in n.Props!)
                    Walk(f, p.Value, s.Element, path, list, max, null);
                break;
            case JKind.Object when s.Props != null:
                foreach (var p in n.Props!)
                if (s.Props.TryGetValue(p.Key, out var ps))
                    Walk(f, p.Value, ps, path, list, max, p.Key);
                foreach (var (k, ps) in s.Props)
                    if (ps.Required && n.Get(k) == null)
                        list.Add(new DataProblem(JsonDoc.DisplayPath(n), false, $"missing required '{k}'"));
                break;
        }
    }
}

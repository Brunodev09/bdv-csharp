// [wyrdmark-editor] Data Tables: validate a file against the C# records it is read into (a full round trip — deserialise with
// the game's own JSON options, serialise back, compare: keys no member keeps, values the types change), and diff a file
// against a reference copy (WYRDMARK: the TS game's export) row by row (rows matched by id), field by field.
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

internal static class DataRoundTrip
{
    public sealed record Result(bool Equal, List<(string Path, string File, string RoundTrip)> Diffs, string? Error, double Ms, string Type);

    private static readonly JsonSerializerOptions Default = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    /// <summary>Round-trip the file's current text through <see cref="DataFile.ClrType"/> (null when the file has no C# type).</summary>
    public static Result? Check(DataFile f, int maxDiffs = 200)
    {
        if (f.ClrType == null || f.Doc == null)
            return null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        JsonSerializerOptions opts = Default;
        try
        {
            if (f.Source?.JsonOptions is { } o)
                opts = o;
        }
        catch { }
        try
        {
            var raw = JsonNode.Parse(f.Text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var typed = JsonSerializer.Deserialize(f.Text, f.ClrType, opts);
            var back = JsonSerializer.SerializeToNode(typed, f.ClrType, opts);
            var diffs = new List<(string, string, string)>();
            Compare(raw, back, "", diffs, maxDiffs);
            return new Result(diffs.Count == 0, diffs, null, sw.Elapsed.TotalMilliseconds, DataSchemas.Pretty(f.ClrType));
        }
        catch (Exception e)
        {
            var inner = e is System.Reflection.TargetInvocationException { InnerException: { } ie } ? ie : e;
            return new Result(false, new(), $"{inner.GetType().Name}: {inner.Message}", sw.Elapsed.TotalMilliseconds, DataSchemas.Pretty(f.ClrType));
        }
    }

    /// <summary>JSON equality with key order ignored and numbers compared as doubles; every difference with its path.</summary>
    private static void Compare(JsonNode? a, JsonNode? b, string path, List<(string, string, string)> diffs, int max)
    {
        if (diffs.Count >= max)
            return;
        if (a is null || b is null)
        {
            if (a is null && b is null)
                return;
            // a null written by the file that the record drops (or the other way round) is not a change of meaning
            if (a is JsonValue av0 && av0.GetValueKind() == JsonValueKind.Null || b is JsonValue bv0 && bv0.GetValueKind() == JsonValueKind.Null)
                return;
            diffs.Add((path, Short(a), Short(b)));
            return;
        }
        switch (a)
        {
            case JsonObject ao when b is JsonObject bo:
                foreach (var (k, v) in ao)
                {
                    if (!bo.TryGetPropertyValue(k, out var bv))
                    {
                        // keys missing after the round trip: no member keeps them (a null / default the record omits is fine)
                        if (v is JsonValue nv && nv.GetValueKind() == JsonValueKind.Null)
                            continue;
                        diffs.Add((Join(path, k), Short(v), "(dropped: no C# member)"));
                        if (diffs.Count >= max)
                            return;
                        continue;
                    }
                    Compare(v, bv, Join(path, k), diffs, max);
                }
                foreach (var (k, v) in bo)
                    if (!ao.ContainsKey(k) && v is not null && !(v is JsonValue nv2 && (nv2.GetValueKind() == JsonValueKind.Null || IsDefault(nv2))))
                    {
                        diffs.Add((Join(path, k), "(absent)", Short(v)));
                        if (diffs.Count >= max)
                            return;
                    }
                return;
            case JsonArray aa when b is JsonArray ba:
                if (aa.Count != ba.Count)
                {
                    diffs.Add((path, $"{aa.Count} items", $"{ba.Count} items"));
                    return;
                }
                for (int i = 0; i < aa.Count; i++)
                    Compare(aa[i], ba[i], $"{path}[{RowKey(aa[i], i)}]", diffs, max);
                return;
            case JsonValue va when b is JsonValue vb:
                if (va.GetValueKind() == JsonValueKind.Number && vb.GetValueKind() == JsonValueKind.Number)
                {
                    double x = va.GetValue<double>(), y = vb.GetValue<double>();
                    if (x != y)
                        diffs.Add((path, Short(a), Short(b)));
                    return;
                }
                if (va.ToJsonString() != vb.ToJsonString())
                    diffs.Add((path, Short(a), Short(b)));
                return;
            default:
                diffs.Add((path, Short(a), Short(b)));
                return;
        }
    }

    private static bool IsDefault(JsonValue v) => v.GetValueKind() switch
    {
        JsonValueKind.False => true,
        JsonValueKind.Number => v.GetValue<double>() == 0,
        JsonValueKind.String => v.GetValue<string>().Length == 0,
        _ => false,
    };

    internal static string Join(string path, string key) => path.Length == 0 ? key : key.All(c => char.IsLetterOrDigit(c) || c == '_') ? $"{path}.{key}" : $"{path}[\"{key}\"]";
    internal static string RowKey(JsonNode? n, int i) => n is JsonObject o && o.TryGetPropertyValue("id", out var id) && id is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : i.ToString();
    internal static string Short(JsonNode? n)
    {
        var s = n?.ToJsonString() ?? "null";
        return s.Length > 120 ? s[..117] + "…" : s;
    }
}

internal static class DataDiff
{
    public sealed record Change(string Path, string Kind, string Ours, string Theirs, JsonNode? TheirValue);

    /// <summary>Every difference between our file and the reference: rows of arrays of objects matched by id (added / removed rows),
    /// object keys by name, values as JSON (numbers as doubles).</summary>
    public static List<Change> Compare(JsonNode? ours, JsonNode? theirs, int max = 5000)
    {
        var res = new List<Change>();
        Walk(ours, theirs, "", res, max);
        return res;
    }

    private static string? IdOf(JsonNode? n) => n is JsonObject o && o.TryGetPropertyValue("id", out var id) && id is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static void Walk(JsonNode? a, JsonNode? b, string path, List<Change> res, int max)
    {
        if (res.Count >= max)
            return;
        if (a is JsonObject ao && b is JsonObject bo)
        {
            foreach (var (k, v) in ao)
            {
                if (!bo.TryGetPropertyValue(k, out var bv))
                {
                    res.Add(new(DataRoundTrip.Join(path, k), "only ours", DataRoundTrip.Short(v), "—", null));
                    continue;
                }
                Walk(v, bv, DataRoundTrip.Join(path, k), res, max);
            }
            foreach (var (k, v) in bo)
            if (!ao.ContainsKey(k))
                res.Add(new(DataRoundTrip.Join(path, k), "only theirs", "—", DataRoundTrip.Short(v), v?.DeepClone()));
            return;
        }
        if (a is JsonArray aa && b is JsonArray ba)
        {
            bool byId = aa.Count > 0 && ba.Count > 0 && aa.All(x => IdOf(x) != null) && ba.All(x => IdOf(x) != null);
            if (byId)
            {
                var theirs = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                foreach (var x in ba)
                    theirs.TryAdd(IdOf(x)!, x);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var x in aa)
                {
                    var id = IdOf(x)!;
                    seen.Add(id);
                    if (!theirs.TryGetValue(id, out var y))
                    {
                        res.Add(new($"{path}[{id}]", "row only ours", "row", "—", null));
                        continue;
                    }
                    Walk(x, y, $"{path}[{id}]", res, max);
                }
                foreach (var y in ba)
                if (!seen.Contains(IdOf(y)!))
                    res.Add(new($"{path}[{IdOf(y)}]", "row only theirs", "—", "row", y?.DeepClone()));
                return;
            }
            int n = Math.Max(aa.Count, ba.Count);
            if (aa.Count != ba.Count && !aa.Concat(ba).Any(x => x is JsonObject or JsonArray))
            {
                res.Add(new(path, "changed", DataRoundTrip.Short(aa), DataRoundTrip.Short(ba), ba.DeepClone()));
                return;
            }
            for (int i = 0; i < n; i++)
            {
                if (i >= aa.Count)
                {
                    res.Add(new($"{path}[{i}]", "only theirs", "—", DataRoundTrip.Short(ba[i]), ba[i]?.DeepClone()));
                    continue;
                }
                if (i >= ba.Count)
                {
                    res.Add(new($"{path}[{i}]", "only ours", DataRoundTrip.Short(aa[i]), "—", null));
                    continue;
                }
                Walk(aa[i], ba[i], $"{path}[{i}]", res, max);
            }
            return;
        }
        bool equal = a is JsonValue va && b is JsonValue vb && va.GetValueKind() == JsonValueKind.Number && vb.GetValueKind() == JsonValueKind.Number
            ? va.GetValue<double>() == vb.GetValue<double>()
            : (a?.ToJsonString() ?? "null") == (b?.ToJsonString() ?? "null");
        if (!equal)
            res.Add(new(path, "changed", DataRoundTrip.Short(a), DataRoundTrip.Short(b), b?.DeepClone()));
    }
}

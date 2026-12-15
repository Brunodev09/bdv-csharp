using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>
/// The text layout of standard data files (scenes, resources, presets): two-space indentation, and any object or
/// array holding only plain values written on one line when it fits — <c>"position": { "x": 2, "y": 0, "z": -3 }</c>,
/// <c>"groups": ["enemies", "flying"]</c>. One edited value is one changed line in a diff, and a file reads top-down.
/// Strings are not over-escaped (<c>+</c>, <c>&lt;</c>, non-ASCII stay as written).
/// </summary>
public static class JsonFormat
{
    private static readonly JsonSerializerOptions Scalar = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Pretty(JsonNode? node, int width = 100)
    {
        var sb = new StringBuilder();
        Write(sb, node, 0, width);
        sb.Append('\n');
        return sb.ToString();
    }

    /// <summary>Re-layout JSON text (comments and trailing commas are accepted on input).</summary>
    public static string Pretty(string json, int width = 100)
        => Pretty(JsonNode.Parse(json, null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }), width);

    private static bool IsFlat(JsonNode? n) => n switch
    {
        JsonObject o => o.All(kv => kv.Value is not (JsonObject or JsonArray)),
        JsonArray a => a.All(v => v is not (JsonObject or JsonArray)),
        _ => true,
    };

    private static string Inline(JsonNode? n) => n switch
    {
        null => "null",
        JsonObject o => o.Count == 0 ? "{}" : "{ " + string.Join(", ", o.Select(kv => $"{Key(kv.Key)}: {Inline(kv.Value)}")) + " }",
        JsonArray a => "[" + string.Join(", ", a.Select(Inline)) + "]",
        _ => n.ToJsonString(Scalar),
    };

    private static string Key(string k) => JsonValue.Create(k).ToJsonString(Scalar);

    private static void Write(StringBuilder sb, JsonNode? n, int indent, int width)
    {
        if (n is not (JsonObject or JsonArray) || (IsFlat(n) && indent + Inline(n).Length <= width))
        {
            sb.Append(Inline(n));
            return;
        }
        var pad = new string(' ', indent + 2);
        if (n is JsonObject o)
        {
            sb.Append("{\n");
            int i = 0;
            foreach (var (k, v) in o)
            {
                sb.Append(pad).Append(Key(k)).Append(": ");
                Write(sb, v, indent + 2, width);
                if (++i < o.Count)
                    sb.Append(',');
                sb.Append('\n');
            }
            sb.Append(' ', indent).Append('}');
        }
        else
        {
            var a = (JsonArray)n;
            sb.Append("[\n");
            for (int i = 0; i < a.Count; i++)
            {
                sb.Append(pad);
                Write(sb, a[i], indent + 2, width);
                if (i < a.Count - 1)
                    sb.Append(',');
                sb.Append('\n');
            }
            sb.Append(' ', indent).Append(']');
        }
    }
}

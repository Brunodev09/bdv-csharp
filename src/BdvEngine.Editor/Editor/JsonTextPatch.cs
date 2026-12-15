using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

/// <summary>
/// Write an edited JSON object back over its file with the smallest textual change: only the values that changed are
/// re-formatted (down to the second level — one input action, one autoload), everything else keeps its hand layout,
/// alignment and comments-free spacing. Falls back to a full <see cref="JsonFormat.Pretty"/> when keys were added,
/// removed or reordered at a level. Keeps diffs of project.json reviewable.
/// </summary>
public static class JsonTextPatch
{
    public static string Patch(string originalText, JsonObject updated)
    {
        JsonObject? orig;
        try
        {
            orig = JsonNode.Parse(originalText, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }) as JsonObject;
        }
        catch { orig = null; }
        if (orig == null)
            return Full(updated);
        var bytes = Encoding.UTF8.GetBytes(originalText);
        int start = Array.IndexOf(bytes, (byte)'{');
        if (start < 0)
            return Full(updated);
        var result = PatchObject(bytes, start, orig, updated, 0);
        return result ?? Full(updated);
    }

    private static string Full(JsonObject o)
    {
        var t = JsonFormat.Pretty(o);
        return t.EndsWith('\n') ? t : t + "\n";
    }

    /// <summary>The object starting at <paramref name="start"/> patched to <paramref name="upd"/>, as the whole file text
    /// (null: can't patch at this level).</summary>
    private static string? PatchObject(byte[] buf, int start, JsonObject orig, JsonObject upd, int depth)
    {
        var replacements = new List<(int Start, int End, string Text)>();
        if (!Collect(buf, start, orig, upd, depth, replacements))
            return null;
        if (replacements.Count == 0)
            return Encoding.UTF8.GetString(buf);
        var sb = new List<byte>(buf.Length + 256);
        int pos = 0;
        foreach (var (s, e, text) in replacements.OrderBy(r => r.Start))
        {
            for (int i = pos; i < s; i++)
                sb.Add(buf[i]);
            sb.AddRange(Encoding.UTF8.GetBytes(text));
            pos = e;
        }
        for (int i = pos; i < buf.Length; i++)
            sb.Add(buf[i]);
        return Encoding.UTF8.GetString(sb.ToArray());
    }

    private static bool Collect(byte[] buf, int start, JsonObject orig, JsonObject upd, int depth, List<(int, int, string)> repl)
    {
        var ok = orig.Select(kv => kv.Key).ToList();
        var uk = upd.Select(kv => kv.Key).ToList();
        if (!ok.SequenceEqual(uk))
            return false;   // added / removed / reordered keys: re-format this level
        var spans = Spans(buf, start);
        if (spans == null || spans.Count != ok.Count)
            return false;
        foreach (var (key, vs, ve) in spans)
        {
            var a = orig[key];
            var b = upd[key];
            if (JsonNode.DeepEquals(a, b))
                continue;
            if (depth < 1 && a is JsonObject ao && b is JsonObject bo && buf[vs] == (byte)'{')
            {
                var inner = new List<(int, int, string)>();
                if (Collect(buf, vs, ao, bo, depth + 1, inner))
                {
                    repl.AddRange(inner);
                    continue;
                }
            }
            repl.Add((vs, ve, Indent(Format(b), LineIndent(buf, vs))));
        }
        return true;
    }

    private static string Format(JsonNode? n) => n == null ? "null" : JsonFormat.Pretty(n).TrimEnd('\n', '\r');

    private static string Indent(string text, string indent)
    {
        if (!text.Contains('\n'))
            return text;
        var lines = text.Split('\n');
        for (int i = 1; i < lines.Length; i++)
            lines[i] = indent + lines[i];
        return string.Join('\n', lines);
    }

    /// <summary>Leading whitespace of the line holding byte <paramref name="at"/>.</summary>
    private static string LineIndent(byte[] buf, int at)
    {
        int ls = at;
        while (ls > 0 && buf[ls - 1] != (byte)'\n')
            ls--;
        int e = ls;
        while (e < buf.Length && (buf[e] == (byte)' ' || buf[e] == (byte)'\t'))
            e++;
        return Encoding.UTF8.GetString(buf, ls, e - ls);
    }

    /// <summary>(key, value start, value end) of each property of the object starting at <paramref name="start"/>.</summary>
    private static List<(string Key, int Start, int End)>? Spans(byte[] buf, int start)
    {
        try
        {
            var reader = new Utf8JsonReader(buf.AsSpan(start), new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                return null;
            var list = new List<(string, int, int)>();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                    break;
                if (reader.TokenType != JsonTokenType.PropertyName)
                    return null;
                var key = reader.GetString()!;
                if (!reader.Read())
                    return null;
                int vs = start + (int)reader.TokenStartIndex;
                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                    reader.Skip();
                int ve = start + (int)reader.BytesConsumed;
                list.Add((key, vs, ve));
            }
            return list;
        }
        catch { return null; }
    }
}

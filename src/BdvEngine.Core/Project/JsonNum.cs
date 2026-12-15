using System.Globalization;
using System.Text.Json.Nodes;

namespace BdvEngine;

/// <summary>Number/bool reads that work on parsed and in-memory <see cref="JsonNode"/>s alike.</summary>
internal static class JsonNum
{
    public static double D(JsonNode n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d))
                return d;
            if (v.TryGetValue<float>(out var f))
                return f;
            if (v.TryGetValue<int>(out var i))
                return i;
            if (v.TryGetValue<long>(out var l))
                return l;
            if (v.TryGetValue<decimal>(out var m))
                return (double)m;
            if (v.TryGetValue<short>(out var sh))
                return sh;
            if (v.TryGetValue<byte>(out var by))
                return by;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p))
                return p;
        }
        return double.Parse(n.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    public static bool Bool(JsonNode n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<bool>(out var b))
                return b;
            if (v.TryGetValue<string>(out var s))
                return s is "true" or "True" or "1";
        }
        return D(n) != 0;
    }

    public static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

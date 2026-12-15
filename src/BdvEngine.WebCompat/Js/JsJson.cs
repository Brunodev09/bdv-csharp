using System.Collections;
using System.Globalization;
using System.Text;
using BdvEngine.Three;

namespace BdvEngine.Js;

/// <summary>JS <c>JSON.stringify</c> / <c>JSON.parse</c> with JS key order and number formatting. Parsed objects are
/// <see cref="JsObject"/>s (dynamic); <c>JSON.parse(s) as Foo</c> materialises a generated class.</summary>
/// <summary>An object with a <c>toJSON(key)</c> method (classes / literals declaring one).</summary>
public interface IJsToJson
{
    object? __toJSON(string key);
}

public static class JsJson
{
    /// <summary>SerializeJSONProperty's value preparation: toJSON(key), then the replacer.</summary>
    private static object? Prep(string key, object? v, Func<string, object?, object?>? fn)
    {
        if (v is IJsToJson tj)
            v = tj.__toJSON(key);
        else if (v is IJsObject jo && v is not IJsArray && jo.__tryGet("toJSON", out var f) && f is Delegate d)
            v = JsDyn.Call(d, key);
        else if (v is JsDate dt)
            v = double.IsNaN(dt.getTime()) ? JsNull.Value : dt.toISOString();
        if (fn != null)
            v = fn(key, v);
        return v;
    }

    public static string? stringify(object? value) => stringify(value, null, null);
    public static string? stringify(object? value, object? replacer, object? space = null)
    {
        string gap = space switch
        {
            double d => new string(' ', (int)Math.Clamp(Math.Truncate(d), 0, 10)),
            int i => new string(' ', Math.Clamp(i, 0, 10)),
            string s => s.Length > 10 ? s[..10] : s,
            _ => "",
        };
        List<string>? allow = null;
        Func<string, object?, object?>? fn = null;
        if (replacer is IJsArray ra)
        {
            allow = new List<string>();
            for (int i = 0; i < ra.Count; i++)
            {
                var k = ra.GetBoxed(i);
                var ks = k is string s0 ? s0 : k is double kd ? JsNumber.ToString(kd) : null;
                if (ks != null && !allow.Contains(ks))
                    allow.Add(ks);
            }
        }
        else if (replacer is Delegate d)
            fn = (k, v) => JsDyn.Call(d, k, v);
        var sb = new StringBuilder();
        var stack = new List<object>();
        value = Prep("", value, fn);
        return Ser(sb, value, gap, "", allow, fn, stack) ? sb.ToString() : null;
    }

    private static bool Ser(StringBuilder sb, object? v, string gap, string indent, List<string>? allow, Func<string, object?, object?>? fn, List<object> stack)
    {
        switch (v)
        {
            case null:
                return false;
            case JsNull:
                sb.Append("null");
                return true;
            case bool b:
                sb.Append(b ? "true" : "false");
                return true;
            case double d:
                sb.Append(double.IsFinite(d) ? JsNumber.ToString(d) : "null");
                return true;
            case int i:
                sb.Append(i.ToString(CultureInfo.InvariantCulture));
                return true;
            case float f:
                sb.Append(double.IsFinite(f) ? JsNumber.ToString(f) : "null");
                return true;
            case string s:
                Quote(sb, s);
                return true;
            case Delegate:
                return false;
        }
        if (stack.Contains(v))
            throw new JsError.TypeError("Converting circular structure to JSON");
        stack.Add(v);
        try
        {
            string stepback = indent, inner = indent + gap;
            if (v is IJsArray a)
            {
                if (a.Count == 0)
                {
                    sb.Append("[]");
                    return true;
                }
                sb.Append('[');
                for (int i = 0; i < a.Count; i++)
                {
                    if (i > 0)
                        sb.Append(',');
                    if (gap.Length > 0)
                        sb.Append('\n').Append(inner);
                    var x = Prep(JsNumber.ToString(i), a.GetBoxed(i), fn);
                    if (!Ser(sb, x, gap, inner, allow, fn, stack))
                        sb.Append("null");
                }
                if (gap.Length > 0)
                    sb.Append('\n').Append(stepback);
                sb.Append(']');
                return true;
            }
            if (v is TypedArray ta)
            {
                // typed arrays serialise as objects with index keys
                sb.Append('{');
                for (int i = 0; i < ta.length; i++)
                {
                    if (i > 0)
                        sb.Append(',');
                    if (gap.Length > 0)
                        sb.Append('\n').Append(inner);
                    Quote(sb, JsNumber.ToString(i));
                    sb.Append(gap.Length > 0 ? ": " : ":");
                    sb.Append(JsNumber.ToString(ta[i]));
                }
                if (ta.length > 0 && gap.Length > 0)
                    sb.Append('\n').Append(stepback);
                sb.Append('}');
                return true;
            }
            if (v is IJsObject o)
            {
                var keys = new List<string>();
                JsKeys.Own(o, keys);
                if (allow != null)
                    keys = allow.Where(keys.Contains).ToList();   // the replacer array's order
                bool any = false;
                sb.Append('{');
                foreach (var k in keys)
                {
                    o.__tryGet(k, out var x);
                    x = Prep(k, x, fn);
                    int mark = sb.Length;
                    if (any)
                        sb.Append(',');
                    if (gap.Length > 0)
                        sb.Append('\n').Append(inner);
                    Quote(sb, k);
                    sb.Append(gap.Length > 0 ? ": " : ":");
                    if (!Ser(sb, x, gap, inner, allow, fn, stack))
                    {
                        sb.Length = mark;
                        continue;
                    }
                    any = true;
                }
                if (any && gap.Length > 0)
                    sb.Append('\n').Append(stepback);
                sb.Append('}');
                return true;
            }
            // Map / Set / anything else: no enumerable own properties
            sb.Append("{}");
            return true;
        }
        finally { stack.RemoveAt(stack.Count - 1); }
    }

    public static void Quote(StringBuilder sb, string s)
    {
        sb.Append('"');
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\b':
                    sb.Append("\\b");
                    break;
                case '\f':
                    sb.Append("\\f");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    if (c < 0x20)
                        sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else if (char.IsSurrogate(c))
                    {
                        if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                        {
                            sb.Append(c).Append(s[i + 1]);
                            i++;
                        }
                        else
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                    }
                    else
                        sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    // ── parse ─────────────────────────────────────────────────────────────────────────────────

    public static object? parse(string text) => parse(text, null);
    public static object? parse(string text, Delegate? reviver)
    {
        var p = new Parser(text);
        p.Ws();
        var v = p.Value();
        p.Ws();
        if (p.Pos < text.Length)
            throw p.Unexpected();
        if (reviver != null)
        {
            var root = new JsObject();
            root.set("", v);
            return Revive(root, "", reviver);
        }
        return v;
    }
    private static object? Revive(IJsObject holder, string key, Delegate reviver)
    {
        holder.__tryGet(key, out var val);
        if (val is IJsArray a)
        {
            for (int i = 0; i < a.Count; i++)
            {
                var nv = Revive((IJsObject)a, JsNumber.ToString(i), reviver);
                a.SetBoxed(i, nv);
            }
        }
        else if (val is JsObject o)
        {
            foreach (var k in o.keys())
            {
                var nv = Revive(o, k, reviver);
                if (nv == null)
                    o.delete(k);
                else
                    o.set(k, nv);
            }
        }
        return JsDyn.Call(reviver, key, val);
    }

    private sealed class Parser
    {
        private readonly string _s;
        public int Pos;
        public Parser(string s) => _s = s;
        public void Ws()
        {
            while (Pos < _s.Length && (_s[Pos] == ' ' || _s[Pos] == '\t' || _s[Pos] == '\n' || _s[Pos] == '\r'))
                Pos++;
        }
        public Exception Unexpected()
        {
            if (Pos >= _s.Length)
                return new JsError.SyntaxError("Unexpected end of JSON input");
            var tok = _s[Pos].ToString();
            var shown = _s.Length <= 10 ? _s : null;
            return new JsError.SyntaxError(shown != null
                ? $"Unexpected token '{tok}', \"{shown}\" is not valid JSON"
                : $"Unexpected token '{tok}', ...\"{Snip()}\"... is not valid JSON");
        }
        private string Snip()
        {
            int a = Math.Max(0, Pos - 10), b = Math.Min(_s.Length, Pos + 10);
            return _s[a..b];
        }
        public object? Value()
        {
            if (Pos >= _s.Length)
                throw Unexpected();
            char c = _s[Pos];
            switch (c)
            {
                case '{':
                    {
                        Pos++;
                        var o = new JsObject();
                        Ws();
                        if (Pos < _s.Length && _s[Pos] == '}')
                        {
                            Pos++;
                            return o;
                        }
                        while (true)
                        {
                            Ws();
                            if (Pos >= _s.Length || _s[Pos] != '"')
                                throw Unexpected();
                            var k = Str();
                            Ws();
                            if (Pos >= _s.Length || _s[Pos] != ':')
                                throw Unexpected();
                            Pos++;
                            Ws();
                            o.set(k, Value());
                            Ws();
                            if (Pos < _s.Length && _s[Pos] == ',')
                            {
                                Pos++;
                                continue;
                            }
                            if (Pos < _s.Length && _s[Pos] == '}')
                            {
                                Pos++;
                                return o;
                            }
                            throw Unexpected();
                        }
                    }
                case '[':
                    {
                        Pos++;
                        var a = new JsArray<object?>();
                        Ws();
                        if (Pos < _s.Length && _s[Pos] == ']')
                        {
                            Pos++;
                            return a;
                        }
                        while (true)
                        {
                            Ws();
                            a.push(Value());
                            Ws();
                            if (Pos < _s.Length && _s[Pos] == ',')
                            {
                                Pos++;
                                continue;
                            }
                            if (Pos < _s.Length && _s[Pos] == ']')
                            {
                                Pos++;
                                return a;
                            }
                            throw Unexpected();
                        }
                    }
                case '"':
                    return Str();
                case 't':
                    return Lit("true", true);
                case 'f':
                    return Lit("false", false);
                case 'n':
                    Lit("null", null);
                    return JsNull.Value;
                default:
                    if (c == '-' || char.IsAsciiDigit(c))
                        return Num();
                    throw Unexpected();
            }
        }
        private object? Lit(string word, object? v)
        {
            if (string.CompareOrdinal(_s, Pos, word, 0, word.Length) != 0)
            {
                for (int i = 0; i < word.Length; i++)
                {
                    if (Pos + i >= _s.Length || _s[Pos + i] != word[i])
                    {
                        Pos += i;
                        throw Unexpected();
                    }
                }
            }
            Pos += word.Length;
            return v;
        }
        private double Num()
        {
            int st = Pos;
            if (_s[Pos] == '-')
                Pos++;
            if (Pos >= _s.Length)
                throw Unexpected();
            if (_s[Pos] == '0')
                Pos++;
            else if (char.IsAsciiDigit(_s[Pos]))
            while (Pos < _s.Length && char.IsAsciiDigit(_s[Pos]))
                Pos++;
            else
                throw Unexpected();
            if (Pos < _s.Length && _s[Pos] == '.')
            {
                Pos++;
                if (Pos >= _s.Length || !char.IsAsciiDigit(_s[Pos]))
                    throw Unexpected();
                while (Pos < _s.Length && char.IsAsciiDigit(_s[Pos]))
                    Pos++;
            }
            if (Pos < _s.Length && (_s[Pos] == 'e' || _s[Pos] == 'E'))
            {
                Pos++;
                if (Pos < _s.Length && (_s[Pos] == '+' || _s[Pos] == '-'))
                    Pos++;
                if (Pos >= _s.Length || !char.IsAsciiDigit(_s[Pos]))
                    throw Unexpected();
                while (Pos < _s.Length && char.IsAsciiDigit(_s[Pos]))
                    Pos++;
            }
            return double.Parse(_s.AsSpan(st, Pos - st), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        private string Str()
        {
            Pos++;
            var sb = new StringBuilder();
            while (true)
            {
                if (Pos >= _s.Length)
                    throw new JsError.SyntaxError("Unterminated string in JSON at position " + Pos);
                char c = _s[Pos++];
                if (c == '"')
                    return sb.ToString();
                if (c < 0x20)
                {
                    Pos--;
                    throw new JsError.SyntaxError($"Bad control character in string literal in JSON at position {Pos}");
                }
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (Pos >= _s.Length)
                    throw Unexpected();
                char e = _s[Pos++];
                switch (e)
                {
                    case '"':
                        sb.Append('"');
                        break;
                    case '\\':
                        sb.Append('\\');
                        break;
                    case '/':
                        sb.Append('/');
                        break;
                    case 'b':
                        sb.Append('\b');
                        break;
                    case 'f':
                        sb.Append('\f');
                        break;
                    case 'n':
                        sb.Append('\n');
                        break;
                    case 'r':
                        sb.Append('\r');
                        break;
                    case 't':
                        sb.Append('\t');
                        break;
                    case 'u':
                        if (Pos + 4 > _s.Length)
                            throw Unexpected();
                        sb.Append((char)int.Parse(_s.AsSpan(Pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                        Pos += 4;
                        break;
                    default:
                        Pos--;
                        throw new JsError.SyntaxError($"Bad escaped character in JSON at position {Pos}");
                }
            }
        }
    }
}

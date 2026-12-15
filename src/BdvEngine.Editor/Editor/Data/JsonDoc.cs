using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BdvEngine.Editor;

internal enum JKind
{
    Object, Array, String, Number, True, False, Null
}

/// <summary>A JSON value with its exact span in the source text, so edits rewrite only the characters they change.</summary>
internal sealed class JNode
{
    public JKind Kind;
    public int Start, End;                                   // [Start, End) of the value in the text
    public JNode? Parent;
    public List<JProp>? Props;                               // objects, in file order
    public List<JNode>? Items;                               // arrays
    public string? Str;                                      // decoded string
    public double Num;
    public string? Raw;                                      // number text as written

    public bool IsScalar => Kind is not (JKind.Object or JKind.Array);
    public int Count => Props?.Count ?? Items?.Count ?? 0;
    public JNode? Get(string key) => Props?.FirstOrDefault(p => p.Key == key)?.Value;
    public string? Id => Get("id") is { Kind: JKind.String } n ? n.Str : null;

    /// <summary>The value as a System.Text.Json node (for serialisation / comparisons).</summary>
    public JsonNode? ToNode() => Kind switch
    {
        JKind.Object => new JsonObject(Props!.Select(p => KeyValuePair.Create(p.Key, p.Value.ToNode()))),
        JKind.Array => new JsonArray(Items!.Select(i => i.ToNode()).ToArray()),
        JKind.String => JsonValue.Create(Str),
        JKind.Number => Raw != null && long.TryParse(Raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? JsonValue.Create(l) : JsonValue.Create(Num),
        JKind.True => JsonValue.Create(true),
        JKind.False => JsonValue.Create(false),
        _ => null,
    };

    /// <summary>Short display text for a cell.</summary>
    public string Summary(int max = 60)
    {
        switch (Kind)
        {
            case JKind.String:
                return Str!.Length > max ? Str[..max] + "…" : Str;
            case JKind.Number:
                return Raw ?? Num.ToString(CultureInfo.InvariantCulture);
            case JKind.True:
                return "true";
            case JKind.False:
                return "false";
            case JKind.Null:
                return "null";
            case JKind.Array:
                if (Items!.Count > 0 && Items.All(i => i.IsScalar))
                {
                    var s = "[" + string.Join(", ", Items.Select(i => i.Summary(16))) + "]";
                    return s.Length > max ? $"[{Items.Count}] " + s[..Math.Max(0, max - 8)] + "…" : s;
                }
                return $"[{Items.Count}]";
            default:
                var keys = string.Join(", ", Props!.Take(4).Select(p => p.Value.IsScalar ? $"{p.Key}: {p.Value.Summary(12)}" : p.Key));
                var t = "{" + keys + (Props!.Count > 4 ? ", …" : "") + "}";
                return t.Length > max ? t[..max] + "…}" : t;
        }
    }
}

internal sealed class JProp
{
    public required string Key;
    public int KeyStart, KeyEnd;      // the quoted key literal
    public required JNode Value;
}

/// <summary>One step of a data path: an object key, an array index, or an array item picked by its <c>id</c>.</summary>
internal readonly record struct JSeg(string? Key, int Index, string? Id)
{
    public override string ToString() => Key != null ? Key : Id != null ? $"[{Id}]" : $"[{Index}]";
}

/// <summary>
/// A format-preserving JSON document (comments and trailing commas allowed): parse keeps every value's span, and
/// every edit — set a value, insert/duplicate/remove an array item or object property, rename a key — rewrites only
/// the affected characters, reusing the file's own separators and indentation. The text is the model: after an edit
/// the document is re-parsed (powers.json, 88 KB: ~1 ms).
/// </summary>
internal sealed class JsonDoc
{
    public string Text
    {
        get;
    }
    public JNode Root
    {
        get;
    }

    private JsonDoc(string text, JNode root)
    {
        Text = text;
        Root = root;
    }

    public static JsonDoc Parse(string text)
    {
        var p = new Parser(text);
        p.Ws();
        var root = p.Value(null);
        p.Ws();
        if (p.Pos < text.Length)
            throw new FormatException($"unexpected '{text[p.Pos]}' after the JSON value (line {p.Line(p.Pos)})");
        return new JsonDoc(text, root);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  paths
    // ═════════════════════════════════════════════════════════════════════

    /// <summary><c>POWER_LIST[0].levels[0].mana</c>, <c>POWER_LIST[meteor].levels[1]</c> (id), <c>CLASS_DEFS.warrior.hp</c>,
    /// <c>a["key with.dots"]</c>, <c>[3]</c> for a top-level array.</summary>
    public static List<JSeg> ParsePath(string path)
    {
        var segs = new List<JSeg>();
        int i = 0;
        path = path.Trim();
        if (path.StartsWith('$'))
            i = 1;
        while (i < path.Length)
        {
            char c = path[i];
            if (c == '.')
            {
                i++;
                continue;
            }
            if (c == '[')
            {
                int close = path.IndexOf(']', i);
                if (close < 0)
                    throw new FormatException($"unclosed [ in '{path}'");
                var inner = path[(i + 1)..close].Trim();
                i = close + 1;
                if (inner.Length >= 2 && (inner[0] == '"' || inner[0] == '\'') && inner[^1] == inner[0])
                    segs.Add(new JSeg(inner[1..^1], -1, null));
                else if (int.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
                    segs.Add(new JSeg(null, idx, null));
                else if (inner.StartsWith("id=", StringComparison.Ordinal))
                    segs.Add(new JSeg(null, -1, inner[3..]));
                else
                    segs.Add(new JSeg(null, -1, inner));
                continue;
            }
            int e = i;
            while (e < path.Length && path[e] != '.' && path[e] != '[')
                e++;
            segs.Add(new JSeg(path[i..e], -1, null));
            i = e;
        }
        return segs;
    }

    public static string FormatPath(IEnumerable<JSeg> segs)
    {
        var sb = new StringBuilder();
        foreach (var s in segs)
        {
            if (s.Key != null)
            {
                bool plain = s.Key.Length > 0 && s.Key.All(ch => char.IsLetterOrDigit(ch) || ch is '_' or '-');
                if (plain)
                {
                    if (sb.Length > 0)
                        sb.Append('.');
                    sb.Append(s.Key);
                }
                else
                    sb.Append("[\"").Append(s.Key).Append("\"]");
            }
            else if (s.Id != null)
                sb.Append('[').Append(s.Id).Append(']');
            else
                sb.Append('[').Append(s.Index).Append(']');
        }
        return sb.ToString();
    }

    public JNode? Resolve(IReadOnlyList<JSeg> segs)
    {
        var n = Root;
        foreach (var s in segs)
        {
            n = Step(n, s);
            if (n == null)
                return null;
        }
        return n;
    }

    public static JNode? Step(JNode n, JSeg s)
    {
        if (s.Key != null)
            return n.Kind == JKind.Object ? n.Get(s.Key) : null;
        if (n.Kind == JKind.Array)
        {
            if (s.Id == null)
                return s.Index >= 0 && s.Index < n.Items!.Count ? n.Items[s.Index] : null;
            return n.Items!.FirstOrDefault(i => i.Id == s.Id) ?? n.Items!.FirstOrDefault(i => i.Get("name") is { Kind: JKind.String } nm && nm.Str == s.Id);
        }
        if (n.Kind == JKind.Object)
        {
            if (s.Id != null)
                return n.Get(s.Id);
            if (s.Index >= 0 && s.Index < n.Props!.Count)
                return n.Props[s.Index].Value;
        }
        return null;
    }

    /// <summary>The path of <paramref name="target"/> with plain indices (what the editor uses internally).</summary>
    public static List<JSeg> PathOf(JNode target)
    {
        var segs = new List<JSeg>();
        for (var n = target; n.Parent != null; n = n.Parent)
        {
            var p = n.Parent;
            if (p.Kind == JKind.Array)
                segs.Add(new JSeg(null, p.Items!.IndexOf(n), null));
            else
                segs.Add(new JSeg(p.Props!.First(x => ReferenceEquals(x.Value, n)).Key, -1, null));
        }
        segs.Reverse();
        return segs;
    }

    /// <summary>Same path, array items named by their <c>id</c> where they have one (stable for humans and agents).</summary>
    public static string DisplayPath(JNode target)
    {
        var segs = new List<JSeg>();
        for (var n = target; n.Parent != null; n = n.Parent)
        {
            var p = n.Parent;
            if (p.Kind == JKind.Array)
                segs.Add(n.Id is { } id && p.Items!.Count(i => i.Id == id) == 1 ? new JSeg(null, -1, id) : new JSeg(null, p.Items!.IndexOf(n), null));
            else
                segs.Add(new JSeg(p.Props!.First(x => ReferenceEquals(x.Value, n)).Key, -1, null));
        }
        segs.Reverse();
        return FormatPath(segs);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  edits (each returns the new text)
    // ═════════════════════════════════════════════════════════════════════

    private static readonly JsonSerializerOptions StrOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Quote(string s) => JsonSerializer.Serialize(s, StrOpts);

    /// <summary>JSON text for a number, keeping integers integral and floats short (0.1, not 0.10000000149).</summary>
    public static string Number(double v, bool integerHint)
    {
        if (double.IsNaN(v) || double.IsInfinity(v))
            return "0";
        if (integerHint && Math.Abs(v - Math.Round(v)) < 1e-9 && Math.Abs(v) < 9e15)
            return ((long)Math.Round(v)).ToString(CultureInfo.InvariantCulture);
        var r = Math.Round(v, 6);
        if (Math.Abs(r - Math.Round(r)) < 1e-12 && Math.Abs(r) < 9e15)
            return ((long)Math.Round(r)).ToString(CultureInfo.InvariantCulture);
        return r.ToString("0.######", CultureInfo.InvariantCulture);
    }

    public string Replace(JNode n, string json) => Text[..n.Start] + json + Text[n.End..];

    /// <summary>Insert <paramref name="json"/> into an array before index <paramref name="index"/> (Count = append).</summary>
    public string InsertItem(JNode array, int index, string json)
    {
        var items = array.Items!;
        index = Math.Clamp(index, 0, items.Count);
        if (items.Count == 0)
        {
            var inner = Text[(array.Start + 1)..(array.End - 1)];
            if (inner.Contains('\n'))
            {
                var ind = IndentOf(array.Start);
                return Text[..(array.Start + 1)] + "\n" + ind + "  " + json + "\n" + ind + "]" + Text[array.End..];
            }
            return Text[..(array.Start + 1)] + json + "]" + Text[array.End..];
        }
        string sep = Separator(items.Select(i => i.Start).ToList(), array.Start + 1, items[0].Start);
        if (index < items.Count)
            return Text[..items[index].Start] + json + sep + Text[items[index].Start..];
        var last = items[^1];
        return Text[..last.End] + sep + json + Text[last.End..];
    }

    public string RemoveItem(JNode array, int index)
    {
        var items = array.Items!;
        if (index < 0 || index >= items.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        if (items.Count == 1)
            return Text[..(array.Start + 1)] + Text[TrimClose(array)..];
        if (index < items.Count - 1)
            return Text[..items[index].Start] + Text[items[index + 1].Start..];
        return Text[..items[index - 1].End] + Text[items[index].End..];
    }

    /// <summary>Insert a property <c>"key": json</c> before position <paramref name="index"/> (Count = append).</summary>
    public string InsertProp(JNode obj, int index, string key, string json)
    {
        var props = obj.Props!;
        var entry = Quote(key) + ": " + json;
        if (props.Count > 0)
        {
            // keep the file's own "key": value spacing
            var p0 = props[0];
            var between = Text[p0.KeyEnd..p0.Value.Start];
            entry = Quote(key) + between + json;
        }
        index = Math.Clamp(index, 0, props.Count);
        if (props.Count == 0)
        {
            var inner = Text[(obj.Start + 1)..(obj.End - 1)];
            if (inner.Contains('\n'))
            {
                var ind = IndentOf(obj.Start);
                return Text[..(obj.Start + 1)] + "\n" + ind + "  " + entry + "\n" + ind + "}" + Text[obj.End..];
            }
            return Text[..(obj.Start + 1)] + " " + entry + " }" + Text[obj.End..];
        }
        string sep = Separator(props.Select(p => p.KeyStart).ToList(), obj.Start + 1, props[0].KeyStart);
        if (index < props.Count)
            return Text[..props[index].KeyStart] + entry + sep + Text[props[index].KeyStart..];
        var last = props[^1];
        return Text[..last.Value.End] + sep + entry + Text[last.Value.End..];
    }

    public string RemoveProp(JNode obj, string key)
    {
        var props = obj.Props!;
        int i = props.FindIndex(p => p.Key == key);
        if (i < 0)
            throw new ArgumentException($"no key '{key}'");
        if (props.Count == 1)
            return Text[..(obj.Start + 1)] + Text[TrimClose(obj)..];
        if (i < props.Count - 1)
            return Text[..props[i].KeyStart] + Text[props[i + 1].KeyStart..];
        return Text[..props[i - 1].Value.End] + Text[props[i].Value.End..];
    }

    public string RenameProp(JNode obj, string key, string newKey)
    {
        var p = obj.Props!.FirstOrDefault(x => x.Key == key) ?? throw new ArgumentException($"no key '{key}'");
        if (obj.Props!.Any(x => x.Key == newKey))
            throw new ArgumentException($"'{newKey}' already exists");
        return Text[..p.KeyStart] + Quote(newKey) + Text[p.KeyEnd..];
    }

    /// <summary>Copy a property (a dictionary row) under a new key, right after it.</summary>
    public string DuplicateProp(JNode obj, string key, string newKey)
    {
        var props = obj.Props!;
        int i = props.FindIndex(p => p.Key == key);
        if (i < 0)
            throw new ArgumentException($"no key '{key}'");
        if (props.Any(x => x.Key == newKey))
            throw new ArgumentException($"'{newKey}' already exists");
        var p = props[i];
        var entry = Quote(newKey) + Text[p.KeyEnd..p.Value.End];
        string sep = Separator(props.Select(x => x.KeyStart).ToList(), obj.Start + 1, props[0].KeyStart);
        return Text[..p.Value.End] + sep + entry + Text[p.Value.End..];
    }

    public string MoveItem(JNode array, int from, int to)
    {
        var items = array.Items!;
        if (from == to || from < 0 || to < 0 || from >= items.Count || to >= items.Count)
            return Text;
        var json = Text[items[from].Start..items[from].End];
        var removed = Parse(RemoveItem(array, from));
        var arr2 = removed.Resolve(PathOf(array))!;
        return removed.InsertItem(arr2, to, json);
    }

    public string ItemText(JNode n) => Text[n.Start..n.End];

    /// <summary>The separator between consecutive entries: the comma plus the whitespace run before the 2nd entry
    /// (comments dropped); for a single entry, derived from the whitespace after the opening bracket.</summary>
    private string Separator(List<int> starts, int open, int firstStart)
    {
        if (starts.Count >= 2)
        {
            int s = starts[1];
            int nl = Text.LastIndexOf('\n', s - 1, s - open);
            if (nl >= 0 && nl > starts[0])
                return "," + Text[nl..s];
            return ", ";
        }
        var lead = Text[open..firstStart];
        int n2 = lead.LastIndexOf('\n');
        return n2 >= 0 ? "," + lead[n2..] : ", ";
    }

    /// <summary>Position of the closing bracket's line start whitespace (for emptying a container).</summary>
    private int TrimClose(JNode n) => n.End - 1;

    private string IndentOf(int pos)
    {
        int ls = Text.LastIndexOf('\n', Math.Max(0, pos - 1));
        int i = ls + 1;
        while (i < Text.Length && (Text[i] == ' ' || Text[i] == '\t'))
            i++;
        return Text[(ls + 1)..i];
    }

    // ═════════════════════════════════════════════════════════════════════
    //  parser
    // ═════════════════════════════════════════════════════════════════════

    private sealed class Parser
    {
        private readonly string _t;
        public int Pos;
        public Parser(string t) => _t = t;

        public int Line(int pos)
        {
            int l = 1;
            for (int i = 0; i < pos && i < _t.Length; i++)
            if (_t[i] == '\n')
                l++;
            return l;
        }
        private FormatException Err(string what) => new($"{what} at line {Line(Pos)}");

        public void Ws()
        {
            while (Pos < _t.Length)
            {
                char c = _t[Pos];
                if (c is ' ' or '\t' or '\r' or '\n' or '﻿')
                {
                    Pos++;
                    continue;
                }
                if (c == '/' && Pos + 1 < _t.Length && _t[Pos + 1] == '/')
                {
                    int e = _t.IndexOf('\n', Pos);
                    Pos = e < 0 ? _t.Length : e + 1;
                    continue;
                }
                if (c == '/' && Pos + 1 < _t.Length && _t[Pos + 1] == '*')
                {
                    int e = _t.IndexOf("*/", Pos + 2, StringComparison.Ordinal);
                    Pos = e < 0 ? _t.Length : e + 2;
                    continue;
                }
                break;
            }
        }

        public JNode Value(JNode? parent)
        {
            if (Pos >= _t.Length)
                throw Err("unexpected end");
            char c = _t[Pos];
            var n = new JNode { Start = Pos, Parent = parent };
            switch (c)
            {
                case '{':
                    n.Kind = JKind.Object;
                    n.Props = new List<JProp>();
                    Pos++;
                    while (true)
                    {
                        Ws();
                        if (Pos >= _t.Length)
                            throw Err("unclosed {");
                        if (_t[Pos] == '}')
                        {
                            Pos++;
                            break;
                        }
                        if (_t[Pos] != '"')
                            throw Err($"expected a \"key\" but found '{_t[Pos]}'");
                        int ks = Pos;
                        var key = String();
                        int ke = Pos;
                        Ws();
                        if (Pos >= _t.Length || _t[Pos] != ':')
                            throw Err("expected ':'");
                        Pos++;
                        Ws();
                        var v = Value(n);
                        n.Props.Add(new JProp { Key = key, KeyStart = ks, KeyEnd = ke, Value = v });
                        Ws();
                        if (Pos < _t.Length && _t[Pos] == ',')
                        {
                            Pos++;
                            continue;
                        }
                        Ws();
                        if (Pos < _t.Length && _t[Pos] == '}')
                        {
                            Pos++;
                            break;
                        }
                        throw Err("expected ',' or '}'");
                    }
                    break;
                case '[':
                    n.Kind = JKind.Array;
                    n.Items = new List<JNode>();
                    Pos++;
                    while (true)
                    {
                        Ws();
                        if (Pos >= _t.Length)
                            throw Err("unclosed [");
                        if (_t[Pos] == ']')
                        {
                            Pos++;
                            break;
                        }
                        n.Items.Add(Value(n));
                        Ws();
                        if (Pos < _t.Length && _t[Pos] == ',')
                        {
                            Pos++;
                            continue;
                        }
                        Ws();
                        if (Pos < _t.Length && _t[Pos] == ']')
                        {
                            Pos++;
                            break;
                        }
                        throw Err("expected ',' or ']'");
                    }
                    break;
                case '"':
                    n.Kind = JKind.String;
                    n.Str = String();
                    break;
                case 't':
                    Lit("true");
                    n.Kind = JKind.True;
                    break;
                case 'f':
                    Lit("false");
                    n.Kind = JKind.False;
                    break;
                case 'n':
                    Lit("null");
                    n.Kind = JKind.Null;
                    break;
                default:
                    if (c == '-' || char.IsDigit(c))
                    {
                        int s = Pos;
                        Pos++;
                        while (Pos < _t.Length && (char.IsDigit(_t[Pos]) || _t[Pos] is '.' or 'e' or 'E' or '+' or '-'))
                            Pos++;
                        n.Kind = JKind.Number;
                        n.Raw = _t[s..Pos];
                        if (!double.TryParse(n.Raw, NumberStyles.Float, CultureInfo.InvariantCulture, out n.Num))
                            throw Err($"bad number '{n.Raw}'");
                        break;
                    }
                    throw Err($"unexpected '{c}'");
            }
            n.End = Pos;
            return n;
        }

        private void Lit(string s)
        {
            if (string.CompareOrdinal(_t, Pos, s, 0, s.Length) != 0)
                throw Err($"expected {s}");
            Pos += s.Length;
        }

        private string String()
        {
            Pos++;   // opening quote
            var sb = new StringBuilder();
            while (Pos < _t.Length)
            {
                char c = _t[Pos++];
                if (c == '"')
                    return sb.ToString();
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (Pos >= _t.Length)
                    break;
                char e = _t[Pos++];
                switch (e)
                {
                    case 'n':
                        sb.Append('\n');
                        break;
                    case 't':
                        sb.Append('\t');
                        break;
                    case 'r':
                        sb.Append('\r');
                        break;
                    case 'b':
                        sb.Append('\b');
                        break;
                    case 'f':
                        sb.Append('\f');
                        break;
                    case 'u':
                        if (Pos + 4 <= _t.Length && int.TryParse(_t.AsSpan(Pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var cp))
                        {
                            sb.Append((char)cp);
                            Pos += 4;
                        }
                        break;
                    default:
                        sb.Append(e);
                        break;
                }
            }
            throw Err("unterminated string");
        }
    }
}

using System.Text;
using System.Text.RegularExpressions;

namespace BdvEngine.Js;

/// <summary>
/// JS <c>RegExp</c> on top of .NET <see cref="Regex"/>. The pattern is translated to keep JS semantics: <c>\d \w</c> are
/// ASCII, <c>.</c> excludes line terminators (unless the <c>s</c> flag), <c>^ $</c> follow the <c>m</c> flag's JS meaning,
/// named groups are numbered by position like JS (they become plain groups internally), <c>g</c>/<c>y</c> keep
/// <c>lastIndex</c>. Unsupported syntax throws a SyntaxError at construction with the pattern.
/// </summary>
public sealed class JsRegExp : IJsObject, IJsToString
{
    public readonly string source;
    public readonly string flags;
    public double lastIndex;
    public bool global => flags.Contains('g');
    public bool ignoreCase => flags.Contains('i');
    public bool multiline => flags.Contains('m');
    public bool sticky => flags.Contains('y');
    public bool unicode => flags.Contains('u');
    public bool dotAll => flags.Contains('s');

    private readonly Compiled _c;

    private sealed class Compiled
    {
        public Regex Re = null!;        // unanchored
        public Regex Sticky = null!;    // \G-anchored
        public int GroupCount;          // JS capture groups
        public List<(string Name, int Index)> Names = new();
    }
    private static readonly Dictionary<(string, string), Compiled> _cache = new();

    public JsRegExp(string pattern, string flags = "")
    {
        source = pattern.Length == 0 ? "(?:)" : pattern;
        this.flags = new string(flags.OrderBy(c => "dgimsuvy".IndexOf(c)).ToArray());
        lock (_cache)
        {
            if (!_cache.TryGetValue((pattern, this.flags), out _c!))
            {
                _c = Compile(pattern, this.flags);
                _cache[(pattern, this.flags)] = _c;
            }
        }
    }
    /// <summary>A regex literal <c>/src/flags</c> (a new object per evaluation; the compiled form is cached).</summary>
    public static JsRegExp Literal(string src, string flags) => new(src, flags);

    private static Compiled Compile(string p, string flags)
    {
        bool m = flags.Contains('m'), s = flags.Contains('s'), u = flags.Contains('u') || flags.Contains('v');
        var sb = new StringBuilder();
        var c = new Compiled();
        int group = 0;
        bool inClass = false;
        for (int i = 0; i < p.Length; i++)
        {
            char ch = p[i];
            if (ch == '\\' && i + 1 < p.Length)
            {
                char n = p[++i];
                switch (n)
                {
                    case 'd':
                        sb.Append(inClass ? "0-9" : "[0-9]");
                        continue;
                    case 'D':
                        sb.Append(inClass ? "\\D" : "[^0-9]");
                        continue;
                    case 'w':
                        sb.Append(inClass ? "a-zA-Z0-9_" : "[a-zA-Z0-9_]");
                        continue;
                    case 'W':
                        sb.Append(inClass ? "\\W" : "[^a-zA-Z0-9_]");
                        continue;
                    case '/':
                        sb.Append('/');
                        continue;
                    case 'c':
                        if (i + 1 < p.Length && char.IsAsciiLetter(p[i + 1]))
                        {
                            sb.Append("\\x").Append(((int)(p[++i] % 32)).ToString("X2"));
                            continue;
                        }
                        sb.Append("\\\\c");
                        continue;
                    case 'u':
                        if (u && i + 1 < p.Length && p[i + 1] == '{')
                        {
                            int close = p.IndexOf('}', i);
                            int cp = Convert.ToInt32(p.Substring(i + 2, close - i - 2), 16);
                            foreach (var unit in char.ConvertFromUtf32(cp))
                                sb.Append("\\u").Append(((int)unit).ToString("X4"));
                            i = close;
                            continue;
                        }
                        sb.Append("\\u");
                        continue;
                    case 'k':
                        if (i + 1 < p.Length && p[i + 1] == '<')
                        {
                            int close = p.IndexOf('>', i);
                            var name = p.Substring(i + 2, close - i - 2);
                            var idx = c.Names.FirstOrDefault(x => x.Name == name).Index;
                            sb.Append('\\').Append(idx);
                            i = close;
                            continue;
                        }
                        sb.Append("k");
                        continue;
                    default:
                        if (char.IsAsciiDigit(n) && !inClass)
                        {
                            // backreference \N (JS: to group N; a group not yet closed / > count is legal and matches empty)
                            int j = i;
                            while (j < p.Length && char.IsAsciiDigit(p[j]))
                                j++;
                            sb.Append("(?:\\").Append(p, i, j - i).Append(')');
                            i = j - 1;
                            continue;
                        }
                        sb.Append('\\').Append(n);
                        continue;
                }
            }
            if (inClass)
            {
                if (ch == ']')
                    inClass = false;
                if (ch == '[')
                {
                    sb.Append("\\[");
                    continue;
                }   // JS: '[' is literal inside a class (.NET: subtraction)
                sb.Append(ch);
                continue;
            }
            switch (ch)
            {
                case '[':
                    if (i + 2 < p.Length + 1 && p.AsSpan(i).StartsWith("[^]"))
                    {
                        sb.Append("[\\s\\S]");
                        i += 2;
                        continue;
                    }
                    if (p.AsSpan(i).StartsWith("[]"))
                    {
                        sb.Append("(?!)");
                        i += 1;
                        continue;
                    }
                    inClass = true;
                    sb.Append('[');
                    continue;
                case '.':
                    sb.Append(s ? "[\\s\\S]" : "[^\\n\\r\\u2028\\u2029]");
                    continue;
                case '$':
                    sb.Append(m ? "(?=[\\n\\r\\u2028\\u2029]|\\z)" : "\\z");
                    continue;
                case '^':
                    sb.Append(m ? "(?<=[\\n\\r\\u2028\\u2029]|\\A)" : "\\A");
                    continue;
                case '(':
                    if (i + 1 < p.Length && p[i + 1] == '?')
                    {
                        if (i + 2 < p.Length && p[i + 2] == '<' && i + 3 < p.Length && p[i + 3] != '=' && p[i + 3] != '!')
                        {
                            int close = p.IndexOf('>', i);
                            var name = p.Substring(i + 3, close - i - 3);
                            group++;
                            c.Names.Add((name, group));
                            sb.Append('(');
                            i = close;
                            continue;
                        }
                        sb.Append('(');
                        continue;   // (?: (?= (?! (?<= (?<!
                    }
                    group++;
                    sb.Append('(');
                    continue;
                default:
                    sb.Append(ch);
                    continue;
            }
        }
        c.GroupCount = group;
        var opts = RegexOptions.CultureInvariant;
        if (flags.Contains('i'))
            opts |= RegexOptions.IgnoreCase;
        try
        {
            c.Re = new Regex(sb.ToString(), opts);
            c.Sticky = new Regex("\\G(?:" + sb + ")", opts);
        }
        catch (ArgumentException e)
        {
            throw new JsError.SyntaxError($"Invalid regular expression: /{p}/{flags}: {e.Message} (tsnet translates JS regexps to .NET)");
        }
        return c;
    }

    // ── matching ────────────────────────────────────────────────────────────────────────────────

    private JsRegExpMatch ToMatch(Match m, string input)
    {
        var r = new JsRegExpMatch { index = m.Index, input = input };
        r.push(m.Value);
        for (int g = 1; g <= _c.GroupCount; g++)
            r.push(m.Groups[g].Success ? m.Groups[g].Value : null!);
        if (_c.Names.Count > 0)
        {
            var groups = new JsRecord<string>();
            foreach (var (name, idx) in _c.Names)
                groups.set(name, m.Groups[idx].Success ? m.Groups[idx].Value : null!);
            r.groups = groups;
        }
        return r;
    }

    private Match? MatchAt(string s, int start, bool stickyMode)
    {
        if (start > s.Length)
            return null;
        var m = (stickyMode ? _c.Sticky : _c.Re).Match(s, start);
        return m.Success ? m : null;
    }

    /// <summary>JS <c>re.exec(s)</c> (null when no match).</summary>
    public JsRegExpMatch? exec(string s)
    {
        s ??= "undefined";   // JS: a non-string argument is converted (undefined → "undefined")
        bool g = global, y = sticky;
        int start = g || y ? (int)Math.Max(0, lastIndex) : 0;
        if (start > s.Length)
        {
            lastIndex = 0;
            return null;
        }
        var m = MatchAt(s, start, y);
        if (m == null)
        {
            if (g || y)
                lastIndex = 0;
            return null;
        }
        if (g || y)
            lastIndex = m.Index + m.Length;
        return ToMatch(m, s);
    }
    public bool test(string s) => exec(s ?? "undefined") != null;

    /// <summary><c>s.match(re)</c>.</summary>
    public JsRegExpMatch? Match(string s)
    {
        s ??= "undefined";   // JS: a non-string argument is converted (undefined → "undefined")
        if (!global)
            return exec(s);
        lastIndex = 0;
        var r = new JsRegExpMatch { index = double.NaN };
        int pos = 0;
        while (true)
        {
            var m = MatchAt(s, pos, sticky);
            if (m == null)
                break;
            r.push(m.Value);
            pos = m.Length == 0 ? Advance(s, m.Index) : m.Index + m.Length;
        }
        lastIndex = 0;
        return r.Count == 0 ? null : r;
    }
    private int Advance(string s, int i) => unicode && i + 1 < s.Length && char.IsHighSurrogate(s[i]) && char.IsLowSurrogate(s[i + 1]) ? i + 2 : i + 1;

    /// <summary><c>s.matchAll(re)</c>.</summary>
    public JsIterator<JsRegExpMatch> MatchAll(string s)
    {
        s ??= "undefined";   // JS: a non-string argument is converted (undefined → "undefined")
        if (!global)
            throw new JsError.TypeError("String.prototype.matchAll called with a non-global RegExp argument");
        return JsIterator.From(MatchAllSeq(s, (int)lastIndex));
    }
    private IEnumerable<JsRegExpMatch> MatchAllSeq(string s, int pos)
    {
        while (true)
        {
            var m = MatchAt(s, pos, sticky);
            if (m == null)
                yield break;
            yield return ToMatch(m, s);
            pos = m.Length == 0 ? Advance(s, m.Index) : m.Index + m.Length;
        }
    }

    /// <summary><c>s.search(re)</c>.</summary>
    public double Search(string s)
    {
        s ??= "undefined";
        var m = MatchAt(s, 0, sticky);
        return m?.Index ?? -1;
    }

    private List<Match> Matches(string s, bool all)
    {
        s ??= "undefined";   // JS: a non-string argument is converted (undefined → "undefined")
        var list = new List<Match>();
        int pos = all ? 0 : (sticky ? (int)lastIndex : 0);
        while (true)
        {
            var m = MatchAt(s, pos, sticky);
            if (m == null)
            {
                if (sticky)
                    lastIndex = 0;
                break;
            }
            list.Add(m);
            if (!all)
            {
                if (sticky)
                    lastIndex = m.Index + m.Length;
                break;
            }
            pos = m.Length == 0 ? Advance(s, m.Index) : m.Index + m.Length;
        }
        if (all)
            lastIndex = 0;
        return list;
    }

    /// <summary><c>s.replace(re, replacement)</c> / <c>replaceAll</c> with JS <c>$</c> patterns.</summary>
    public string Replace(string s, string replacement, bool replaceAll)
    {
        s ??= "undefined";   // JS: a non-string argument is converted (undefined → "undefined")
        if (replaceAll && !global)
            throw new JsError.TypeError("replaceAll must be called with a global RegExp");
        var ms = Matches(s, global);
        if (ms.Count == 0)
            return s;
        var sb = new StringBuilder();
        int end = 0;
        foreach (var m in ms)
        {
            sb.Append(s, end, m.Index - end);
            Expand(sb, replacement, m, s);
            end = m.Index + m.Length;
        }
        sb.Append(s, end, s.Length - end);
        return sb.ToString();
    }
    /// <summary><c>s.replace(re, fn)</c>: fn receives [match, p1…pn, offset, input, (groups)].</summary>
    public string Replace(string s, Func<JsArray<object?>, string> fn, bool replaceAll)
    {
        s ??= "undefined";   // JS: a non-string argument is converted (undefined → "undefined")
        if (replaceAll && !global)
            throw new JsError.TypeError("replaceAll must be called with a global RegExp");
        var ms = Matches(s, global);
        if (ms.Count == 0)
            return s;
        var sb = new StringBuilder();
        int end = 0;
        foreach (var m in ms)
        {
            sb.Append(s, end, m.Index - end);
            var args = new JsArray<object?>();
            args.push(m.Value);
            for (int g = 1; g <= _c.GroupCount; g++)
                args.push(m.Groups[g].Success ? m.Groups[g].Value : null);
            args.push((double)m.Index);
            args.push(s);
            if (_c.Names.Count > 0)
            {
                var groups = new JsObject();
                foreach (var (name, idx) in _c.Names)
                    groups.set(name, m.Groups[idx].Success ? m.Groups[idx].Value : null);
                args.push(groups);
            }
            sb.Append(fn(args));
            end = m.Index + m.Length;
        }
        sb.Append(s, end, s.Length - end);
        return sb.ToString();
    }

    private void Expand(StringBuilder sb, string rep, Match m, string s)
    {
        for (int i = 0; i < rep.Length; i++)
        {
            char c = rep[i];
            if (c != '$' || i + 1 >= rep.Length)
            {
                sb.Append(c);
                continue;
            }
            char d = rep[i + 1];
            if (d == '$')
            {
                sb.Append('$');
                i++;
                continue;
            }
            if (d == '&')
            {
                sb.Append(m.Value);
                i++;
                continue;
            }
            if (d == '`')
            {
                sb.Append(s, 0, m.Index);
                i++;
                continue;
            }
            if (d == '\'')
            {
                int e = m.Index + m.Length;
                sb.Append(s, e, s.Length - e);
                i++;
                continue;
            }
            if (char.IsAsciiDigit(d))
            {
                int n1 = d - '0';
                if (i + 2 < rep.Length && char.IsAsciiDigit(rep[i + 2]))
                {
                    int n2 = n1 * 10 + (rep[i + 2] - '0');
                    if (n2 >= 1 && n2 <= _c.GroupCount)
                    {
                        var g2 = m.Groups[n2];
                        if (g2.Success)
                            sb.Append(g2.Value);
                        i += 2;
                        continue;
                    }
                }
                if (n1 >= 1 && n1 <= _c.GroupCount)
                {
                    var g = m.Groups[n1];
                    if (g.Success)
                        sb.Append(g.Value);
                    i++;
                    continue;
                }
                sb.Append(c);
                continue;
            }
            if (d == '<' && _c.Names.Count > 0)
            {
                int close = rep.IndexOf('>', i);
                if (close > 0)
                {
                    var name = rep.Substring(i + 2, close - i - 2);
                    var hit = _c.Names.FirstOrDefault(x => x.Name == name);
                    if (hit.Name != null && m.Groups[hit.Index].Success)
                        sb.Append(m.Groups[hit.Index].Value);
                    i = close;
                    continue;
                }
            }
            sb.Append(c);
        }
    }

    /// <summary><c>s.split(re, limit)</c> (ECMA-262 @@split: captures are spliced into the result).</summary>
    public JsArray<string> Split(string s, double limit = double.PositiveInfinity)
    {
        s ??= "undefined";   // JS: a non-string argument is converted (undefined → "undefined")
        uint lim = double.IsPositiveInfinity(limit) ? uint.MaxValue : Js.ToUint32(limit);
        var a = new JsArray<string>();
        if (lim == 0)
            return a;
        if (s.Length == 0)
        {
            if (MatchAt(s, 0, true) == null)
                a.push(s);
            return a;
        }
        int p = 0, q = 0;
        while (q < s.Length)
        {
            var m = _c.Sticky.Match(s, q);
            if (!m.Success)
            {
                q = Advance(s, q);
                continue;
            }
            int e = Math.Min(m.Index + m.Length, s.Length);
            if (e == p)
            {
                q = Advance(s, q);
                continue;
            }
            a.push(s.Substring(p, q - p));
            if (a.Count >= lim)
                return a;
            p = e;
            for (int g = 1; g <= _c.GroupCount; g++)
            {
                a.push(m.Groups[g].Success ? m.Groups[g].Value : null!);
                if (a.Count >= lim)
                    return a;
            }
            q = p;
        }
        a.push(s.Substring(p));
        return a;
    }

    public string toString() => "/" + source + "/" + flags;
    public override string ToString() => toString();

    string? IJsObject.__className => "RegExp";
    void IJsObject.__keys(List<string> into)
    {
        into.Add("lastIndex");
    }
    bool IJsObject.__tryGet(string key, out object? value)
    {
        value = key switch
        {
            "lastIndex" => lastIndex,
            "source" => source,
            "flags" => flags,
            "global" => global,
            _ => null
        };
        return value != null;
    }
    bool IJsObject.__trySet(string key, object? value)
    {
        if (key == "lastIndex")
        {
            lastIndex = Js.ToNumber(value);
            return true;
        }
        return false;
    }
}

/// <summary>A JS match array (<c>RegExpMatchArray</c>): the matched strings plus <c>index</c>, <c>input</c>, <c>groups</c>.</summary>
public sealed class JsRegExpMatch : JsArray<string>
{
    public double index;
    public string? input;
    public JsRecord<string>? groups;
}

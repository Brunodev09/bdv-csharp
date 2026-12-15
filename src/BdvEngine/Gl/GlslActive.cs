using System.Text;

namespace BdvEngine;

/// <summary>
/// [integration] A small GLSL preprocessor + sampler census, for decisions the engine makes before a program reaches the
/// driver: which uniforms a program variant really declares (hook uniform dedup against the active engine text), and how
/// many samplers each stage uses (the texture budget check before link, <see cref="SamplerBudget"/>).
/// <para>Supports object-like <c>#define</c> / <c>#undef</c>, <c>#ifdef</c> / <c>#ifndef</c> / <c>#if</c> / <c>#elif</c> /
/// <c>#else</c> / <c>#endif</c> with integer expressions (<c>defined</c>, <c>! ~ * / % + - &lt;&lt; &gt;&gt; &lt; &gt; &lt;= &gt;= == !=
/// &amp; ^ | &amp;&amp; ||</c>, parentheses; an undefined identifier is 0). Function-like macros are kept as text (the engine's
/// sources have none in conditions). Line structure is preserved (inactive lines become empty), so line numbers match.</para>
/// </summary>
internal static class GlslActive
{
    /// <summary>The source with inactive conditional branches blanked and directives removed.</summary>
    public static string Text(string src)
    {
        var defs = new Dictionary<string, string>(StringComparer.Ordinal);
        var sb = new StringBuilder(src.Length);
        // stack: (this branch active, some branch of this #if taken, parent active)
        var stack = new Stack<(bool active, bool taken, bool parent)>();
        bool active = true;
        int i = 0;
        while (i < src.Length)
        {
            int e = src.IndexOf('\n', i);
            if (e < 0)
                e = src.Length;
            var line = src.AsSpan(i, e - i);
            // continuation lines (a directive ending in '\')
            while (line.Length > 0 && line[^1] == '\\' && e < src.Length)
            {
                int e2 = src.IndexOf('\n', e + 1);
                if (e2 < 0)
                    e2 = src.Length;
                line = (line[..^1].ToString() + src.AsSpan(e + 1, e2 - e - 1).ToString()).AsSpan();
                e = e2;
            }
            var t = line.TrimStart();
            if (t.Length > 0 && t[0] == '#')
            {
                var d = t[1..].TrimStart();
                int sp = 0;
                while (sp < d.Length && char.IsLetter(d[sp]))
                    sp++;
                var word = d[..sp].ToString();
                var rest = d[sp..].Trim().ToString();
                switch (word)
                {
                    case "ifdef":
                        stack.Push((active, false, active));
                        active = active && defs.ContainsKey(FirstIdent(rest));
                        stack.Push(Pop(stack, active));
                        break;
                    case "ifndef":
                        stack.Push((active, false, active));
                        active = active && !defs.ContainsKey(FirstIdent(rest));
                        stack.Push(Pop(stack, active));
                        break;
                    case "if":
                        stack.Push((active, false, active));
                        active = active && Eval(rest, defs) != 0;
                        stack.Push(Pop(stack, active));
                        break;
                    case "elif":
                        if (stack.Count > 0)
                        {
                            var (_, taken, parent) = stack.Pop();
                            active = parent && !taken && Eval(rest, defs) != 0;
                            stack.Push((active, taken || active, parent));
                        }
                        break;
                    case "else":
                        if (stack.Count > 0)
                        {
                            var (_, taken, parent) = stack.Pop();
                            active = parent && !taken;
                            stack.Push((active, true, parent));
                        }
                        break;
                    case "endif":
                        if (stack.Count > 0)
                        {
                            var (_, _, parent) = stack.Pop();
                            active = parent;
                        }
                        break;
                    case "define" when active:
                        {
                            var name = FirstIdent(rest);
                            if (name.Length > 0)
                            {
                                var body = rest[name.Length..];
                                if (!body.StartsWith('('))
                                    defs[name] = body.Trim();   // object-like only
                            }
                        }
                        break;
                    case "undef" when active:
                        defs.Remove(FirstIdent(rest));
                        break;
                    case "version" or "extension" or "pragma" or "line" when active:
                        sb.Append(line);
                        break;
                }
                sb.Append('\n');
            }
            else
            {
                if (active)
                    sb.Append(line);
                sb.Append('\n');
            }
            i = e + 1;
        }
        return sb.ToString();

        // replace the pushed frame's "taken" with the branch's state
        static (bool, bool, bool) Pop(Stack<(bool active, bool taken, bool parent)> s, bool now)
        {
            var (_, _, parent) = s.Pop();
            return (now, now, parent);
        }
    }

    private static string FirstIdent(string s)
    {
        int a = 0;
        while (a < s.Length && char.IsWhiteSpace(s[a]))
            a++;
        int b = a;
        while (b < s.Length && (char.IsLetterOrDigit(s[b]) || s[b] == '_'))
            b++;
        return s[a..b];
    }

    // ── #if expressions ──
    private static long Eval(string expr, Dictionary<string, string> defs)
    {
        try
        {
            var p = new ExprParser(Expand(expr, defs, 0));
            return p.Parse();
        }
        catch { return 0; }
    }

    private static string Expand(string s, Dictionary<string, string> defs, int depth)
    {
        if (depth > 8)
            return s;
        var sb = new StringBuilder();
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (char.IsLetter(c) || c == '_')
            {
                int b = i;
                while (i < s.Length && (char.IsLetterOrDigit(s[i]) || s[i] == '_'))
                    i++;
                var id = s[b..i];
                if (id == "defined")
                {
                    int j = i;
                    while (j < s.Length && char.IsWhiteSpace(s[j]))
                        j++;
                    bool paren = j < s.Length && s[j] == '(';
                    if (paren)
                        j++;
                    while (j < s.Length && char.IsWhiteSpace(s[j]))
                        j++;
                    int nb = j;
                    while (j < s.Length && (char.IsLetterOrDigit(s[j]) || s[j] == '_'))
                        j++;
                    var name = s[nb..j];
                    while (j < s.Length && char.IsWhiteSpace(s[j]))
                        j++;
                    if (paren && j < s.Length && s[j] == ')')
                        j++;
                    sb.Append(defs.ContainsKey(name) ? " 1 " : " 0 ");
                    i = j;
                    continue;
                }
                if (defs.TryGetValue(id, out var v))
                    sb.Append(' ').Append(Expand(v.Length == 0 ? "1" : v, defs, depth + 1)).Append(' ');
                else
                    sb.Append(" 0 ");
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private sealed class ExprParser
    {
        private readonly string _s;
        private int _p;
        public ExprParser(string s)
        {
            _s = s;
        }
        public long Parse() => Or();
        private void Ws()
        {
            while (_p < _s.Length && char.IsWhiteSpace(_s[_p]))
                _p++;
        }
        private bool Eat(string op)
        {
            Ws();
            if (string.CompareOrdinal(_s, _p, op, 0, op.Length) != 0)
                return false;
            // don't split '&&' into '&' or '<=' into '<'
            if (op.Length == 1 && _p + 1 < _s.Length && (op is "&" or "|") && _s[_p + 1] == op[0])
                return false;
            if (op.Length == 1 && _p + 1 < _s.Length && (op is "<" or ">" or "!" or "=") && _s[_p + 1] == '=')
                return false;
            if (op.Length == 1 && _p + 1 < _s.Length && (op is "<" or ">") && _s[_p + 1] == op[0])
                return false;
            _p += op.Length;
            return true;
        }
        private long Or()
        {
            long v = And();
            while (Eat("||"))
            {
                long r = And();
                v = (v != 0 || r != 0) ? 1 : 0;
            }
            return v;
        }
        private long And()
        {
            long v = BitOr();
            while (Eat("&&"))
            {
                long r = BitOr();
                v = (v != 0 && r != 0) ? 1 : 0;
            }
            return v;
        }
        private long BitOr()
        {
            long v = BitXor();
            while (Eat("|"))
                v |= BitXor();
            return v;
        }
        private long BitXor()
        {
            long v = BitAnd();
            while (Eat("^"))
                v ^= BitAnd();
            return v;
        }
        private long BitAnd()
        {
            long v = Eq();
            while (Eat("&"))
                v &= Eq();
            return v;
        }
        private long Eq()
        {
            long v = Rel();
            while (true)
            {
                if (Eat("=="))
                    v = v == Rel() ? 1 : 0;
                else if (Eat("!="))
                    v = v != Rel() ? 1 : 0;
                else
                    return v;
            }
        }
        private long Rel()
        {
            long v = Shift();
            while (true)
            {
                if (Eat("<="))
                    v = v <= Shift() ? 1 : 0;
                else if (Eat(">="))
                    v = v >= Shift() ? 1 : 0;
                else if (Eat("<"))
                    v = v < Shift() ? 1 : 0;
                else if (Eat(">"))
                    v = v > Shift() ? 1 : 0;
                else
                    return v;
            }
        }
        private long Shift()
        {
            long v = Add();
            while (true)
            {
                if (Eat("<<"))
                    v <<= (int)Add();
                else if (Eat(">>"))
                    v >>= (int)Add();
                else
                    return v;
            }
        }
        private long Add()
        {
            long v = Mul();
            while (true)
            {
                if (Eat("+"))
                    v += Mul();
                else if (Eat("-"))
                    v -= Mul();
                else
                    return v;
            }
        }
        private long Mul()
        {
            long v = Unary();
            while (true)
            {
                if (Eat("*"))
                    v *= Unary();
                else if (Eat("/"))
                {
                    long d = Unary();
                    v = d == 0 ? 0 : v / d;
                }
                else if (Eat("%"))
                {
                    long d = Unary();
                    v = d == 0 ? 0 : v % d;
                }
                else
                    return v;
            }
        }
        private long Unary()
        {
            if (Eat("!"))
                return Unary() == 0 ? 1 : 0;
            if (Eat("~"))
                return ~Unary();
            if (Eat("-"))
                return -Unary();
            if (Eat("+"))
                return Unary();
            return Primary();
        }
        private long Primary()
        {
            Ws();
            if (Eat("("))
            {
                long v = Or();
                Eat(")");
                return v;
            }
            int b = _p;
            while (_p < _s.Length && char.IsLetterOrDigit(_s[_p]))
                _p++;
            var tok = _s[b.._p].TrimEnd('u', 'U', 'l', 'L');
            if (tok.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return Convert.ToInt64(tok[2..], 16);
            return long.TryParse(tok, out var n) ? n : 0;
        }
    }

    // ── samplers ──

    /// <summary>One sampler uniform a stage declares (arrays: <see cref="Count"/> elements) and whether code reachable
    /// from <c>main</c> references it (what GL counts against GL_MAX_TEXTURE_IMAGE_UNITS).</summary>
    public readonly record struct SamplerUse(string Name, string Type, int Count, bool Used);

    private static readonly System.Text.RegularExpressions.Regex SamplerDecl = new(
        @"\buniform\s+(?:(?:lowp|mediump|highp)\s+)?([iu]?sampler\w*|image\w*)\s+(\w+)\s*(?:\[\s*(\d+)\s*\])?\s*;",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The sampler uniforms of one stage's ACTIVE text (<see cref="Text"/>), with reachability from <c>main</c>.</summary>
    public static List<SamplerUse> Samplers(string activeText)
    {
        var list = new List<SamplerUse>();
        var code = StripComments(activeText);
        var decls = SamplerDecl.Matches(code);
        if (decls.Count == 0)
            return list;
        var reach = ReachableText(code);
        foreach (System.Text.RegularExpressions.Match m in decls)
        {
            if (m.Groups[1].Value.StartsWith("image", StringComparison.Ordinal))
                continue;
            var name = m.Groups[2].Value;
            int n = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 1;
            list.Add(new SamplerUse(name, m.Groups[1].Value, n, ContainsIdent(reach, name)));
        }
        return list;
    }

    private static string StripComments(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '/')
            {
                while (i < s.Length && s[i] != '\n')
                    i++;
                if (i < s.Length)
                    sb.Append('\n');
                continue;
            }
            if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < s.Length && !(s[i] == '*' && s[i + 1] == '/'))
                    i++;
                i++;
                sb.Append(' ');
                continue;
            }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    /// <summary>The bodies of the functions reachable from <c>main</c> (top-level function definitions, call graph by
    /// identifier), concatenated.</summary>
    private static string ReachableText(string code)
    {
        // top-level function definitions: "<ret> <name>(...) {" at brace depth 0
        var funcs = new Dictionary<string, List<(int s, int e)>>(StringComparer.Ordinal);
        int depth = 0;
        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            if (c == '{')
            {
                if (depth == 0)
                {
                    // walk back over ") ... (" to the name
                    int j = i - 1;
                    while (j >= 0 && char.IsWhiteSpace(code[j]))
                        j--;
                    if (j >= 0 && code[j] == ')')
                    {
                        int pd = 0, k = j;
                        for (; k >= 0; k--)
                        {
                            if (code[k] == ')')
                                pd++;
                            else if (code[k] == '(' && --pd == 0)
                                break;
                        }
                        int ne = k - 1;
                        while (ne >= 0 && char.IsWhiteSpace(code[ne]))
                            ne--;
                        int nb = ne;
                        while (nb >= 0 && (char.IsLetterOrDigit(code[nb]) || code[nb] == '_'))
                            nb--;
                        var name = code.Substring(nb + 1, ne - nb);
                        int end = MatchBrace(code, i);
                        if (name.Length > 0)
                        {
                            if (!funcs.TryGetValue(name, out var l))
                                funcs[name] = l = new();
                            l.Add((i, end));
                        }
                        i = end;
                        continue;
                    }
                }
                depth++;
            }
            else if (c == '}')
                depth = Math.Max(0, depth - 1);
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        var sb = new StringBuilder();
        if (funcs.ContainsKey("main"))
        {
            queue.Enqueue("main");
            seen.Add("main");
        }
        while (queue.Count > 0)
        {
            var f = queue.Dequeue();
            foreach (var (s, e) in funcs[f])
            {
                var body = code.AsSpan(s, Math.Min(code.Length, e + 1) - s);
                sb.Append(body).Append('\n');
                int i = 0;
                while (i < body.Length)
                {
                    if (char.IsLetter(body[i]) || body[i] == '_')
                    {
                        int b = i;
                        while (i < body.Length && (char.IsLetterOrDigit(body[i]) || body[i] == '_'))
                            i++;
                        var id = body[b..i].ToString();
                        if (funcs.ContainsKey(id) && seen.Add(id))
                            queue.Enqueue(id);
                    }
                    else
                        i++;
                }
            }
        }
        return sb.ToString();
    }

    private static int MatchBrace(string s, int open)
    {
        int d = 0;
        for (int i = open; i < s.Length; i++)
        {
            if (s[i] == '{')
                d++;
            else if (s[i] == '}' && --d == 0)
                return i;
        }
        return s.Length - 1;
    }

    private static bool ContainsIdent(string text, string id)
    {
        int i = 0;
        while ((i = text.IndexOf(id, i, StringComparison.Ordinal)) >= 0)
        {
            bool l = i == 0 || !(char.IsLetterOrDigit(text[i - 1]) || text[i - 1] == '_');
            int r = i + id.Length;
            bool rr = r >= text.Length || !(char.IsLetterOrDigit(text[r]) || text[r] == '_');
            if (l && rr)
                return true;
            i = r;
        }
        return false;
    }
}

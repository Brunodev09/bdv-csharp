namespace BdvEngine.Three;

/// <summary>JS string methods for ported code — mostly for <c>onBeforeCompile</c> shader edits, which are written as
/// <c>shader.vertexShader = shader.vertexShader.replace('#include &lt;begin_vertex&gt;', ...)</c>. Semantics follow JS:
/// <see cref="replace"/> with a string pattern replaces the FIRST occurrence only (and treats <c>$&amp;</c> in the
/// replacement as the match), <see cref="replaceAll"/> every occurrence.</summary>
public static class JsStringExtensions
{
    extension(string s)
    {
        /// <summary>JS <c>str.length</c>.</summary>
        public int length => s.Length;

        /// <summary>JS <c>str.replace(pattern, replacement)</c> for a string pattern: first occurrence only.</summary>
        public string replace(string pattern, string replacement)
        {
            int i = s.IndexOf(pattern, StringComparison.Ordinal);
            if (i < 0)
                return s;
            return string.Concat(s.AsSpan(0, i), Expand(replacement, pattern), s.AsSpan(i + pattern.Length));
        }
        /// <summary>JS <c>str.replace(pattern, fn)</c>: the function receives the match.</summary>
        public string replace(string pattern, Func<string, string> fn)
        {
            int i = s.IndexOf(pattern, StringComparison.Ordinal);
            return i < 0 ? s : string.Concat(s.AsSpan(0, i), fn(pattern), s.AsSpan(i + pattern.Length));
        }
        /// <summary>JS <c>str.replace(/regex/flags, replacement)</c> with a .NET <see cref="System.Text.RegularExpressions.Regex"/>
        /// (pass a regex built with <c>new Regex(...)</c>; every match is replaced, like a <c>/g</c> regex).</summary>
        public string replace(System.Text.RegularExpressions.Regex re, string replacement) => re.Replace(s, replacement.Replace("$&", "$0"));
        /// <summary>JS <c>str.replaceAll(pattern, replacement)</c>.</summary>
        public string replaceAll(string pattern, string replacement) => s.Replace(pattern, Expand(replacement, pattern), StringComparison.Ordinal);
        public bool includes(string sub) => s.Contains(sub, StringComparison.Ordinal);
        public int indexOf(string sub, int from = 0) => s.IndexOf(sub, Math.Clamp(from, 0, s.Length), StringComparison.Ordinal);
        public int lastIndexOf(string sub) => s.LastIndexOf(sub, StringComparison.Ordinal);
        public bool startsWith(string sub) => s.StartsWith(sub, StringComparison.Ordinal);
        public bool endsWith(string sub) => s.EndsWith(sub, StringComparison.Ordinal);
        /// <summary>JS <c>str.slice(start, end)</c> (negative indices count from the end).</summary>
        public string slice(int start, int? end = null)
        {
            int n = s.Length;
            int a = start < 0 ? Math.Max(n + start, 0) : Math.Min(start, n);
            int e = end is int ee ? (ee < 0 ? Math.Max(n + ee, 0) : Math.Min(ee, n)) : n;
            return e > a ? s[a..e] : "";
        }
        /// <summary>JS <c>str.substring(start, end)</c> (arguments swapped when start &gt; end, negatives clamp to 0).</summary>
        public string substring(int start, int? end = null)
        {
            int n = s.Length;
            int a = Math.Clamp(start, 0, n), e = Math.Clamp(end ?? n, 0, n);
            if (a > e)
                (a, e) = (e, a);
            return s[a..e];
        }
        public string charAt(int i) => i >= 0 && i < s.Length ? s[i].ToString() : "";
        public int charCodeAt(int i) => i >= 0 && i < s.Length ? s[i] : 0;
        public string toUpperCase() => s.ToUpperInvariant();
        public string toLowerCase() => s.ToLowerInvariant();
        public string trim() => s.Trim();
        public string trimStart() => s.TrimStart();
        public string trimEnd() => s.TrimEnd();
        public string padStart(int n, string pad = " ") => s.Length >= n || pad.Length == 0 ? s : Fill(n - s.Length, pad) + s;
        public string padEnd(int n, string pad = " ") => s.Length >= n || pad.Length == 0 ? s : s + Fill(n - s.Length, pad);
        public string repeat(int count) => string.Concat(Enumerable.Repeat(s, Math.Max(0, count)));
        /// <summary>JS <c>str.split(sep)</c> (empty separator splits into characters).</summary>
        public List<string> split(string sep) => sep.Length == 0 ? s.Select(c => c.ToString()).ToList() : s.Split(sep).ToList();
    }

    // JS replacement patterns for a string pattern: $& = match, $$ = '$'
    private static string Expand(string replacement, string match)
    {
        if (replacement.IndexOf('$') < 0)
            return replacement;
        var sb = new System.Text.StringBuilder(replacement.Length + match.Length);
        for (int i = 0; i < replacement.Length; i++)
        {
            char c = replacement[i];
            if (c == '$' && i + 1 < replacement.Length)
            {
                char d = replacement[i + 1];
                if (d == '&')
                {
                    sb.Append(match);
                    i++;
                    continue;
                }
                if (d == '$')
                {
                    sb.Append('$');
                    i++;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }
    private static string Fill(int n, string pad)
    {
        var sb = new System.Text.StringBuilder(n);
        while (sb.Length < n)
            sb.Append(pad);
        return sb.ToString(0, n);
    }
}

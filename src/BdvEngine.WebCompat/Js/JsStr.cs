using System.Globalization;
using System.Text;

namespace BdvEngine.Js;

/// <summary>
/// JS <c>String.prototype</c> methods with exact semantics. C# strings are UTF-16 like JS strings, so indices and
/// lengths match code unit for code unit; numeric arguments are JS numbers (ToIntegerOrInfinity applied).
/// </summary>
public static class JsStr
{
    // ── URI coding (ECMA-262 Encode / Decode: UTF-8 percent escapes, uppercase hex) ──
    private const string UriUnreserved = "-_.!~*'()";
    private const string UriReserved = ";/?:@&=+$,#";
    private static string UriEncode(string s, string keep)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        Span<byte> buf = stackalloc byte[4];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 128 && (char.IsAsciiLetterOrDigit(c) || keep.IndexOf(c) >= 0))
            {
                sb.Append(c);
                continue;
            }
            int cp = c;
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                    throw new JsError.URIError("URI malformed");
                cp = char.ConvertToUtf32(c, s[++i]);
            }
            else if (char.IsLowSurrogate(c))
                throw new JsError.URIError("URI malformed");
            int n = new System.Text.Rune(cp).EncodeToUtf8(buf);
            for (int k = 0; k < n; k++)
                sb.Append('%').Append(buf[k].ToString("X2"));
        }
        return sb.ToString();
    }
    private static string UriDecode(string s, string keepEscaped)
    {
        if (s.IndexOf('%') < 0)
            return s;
        var sb = new System.Text.StringBuilder(s.Length);
        var bytes = new List<byte>();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '%')
            {
                sb.Append(s[i]);
                continue;
            }
            int start = i;
            bytes.Clear();
            while (i < s.Length && s[i] == '%')
            {
                if (i + 2 >= s.Length || !byte.TryParse(s.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var b))
                    throw new JsError.URIError("URI malformed");
                bytes.Add(b);
                i += 3;
                if (b < 0x80)
                    break;
                int need = b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : b >= 0xC0 ? 2 : 0;
                if (need == 0)
                    throw new JsError.URIError("URI malformed");
                while (bytes.Count < need)
                {
                    if (i + 2 >= s.Length || s[i] != '%' || !byte.TryParse(s.AsSpan(i + 1, 2), System.Globalization.NumberStyles.HexNumber, null, out var bb))
                        throw new JsError.URIError("URI malformed");
                    bytes.Add(bb);
                    i += 3;
                }
                break;
            }
            i--;
            string dec;
            try
            {
                dec = new System.Text.UTF8Encoding(false, true).GetString(bytes.ToArray());
            }
            catch { throw new JsError.URIError("URI malformed"); }
            if (dec.Length == 1 && keepEscaped.IndexOf(dec[0]) >= 0)
                sb.Append(s, start, i + 1 - start);
            else
                sb.Append(dec);
        }
        return sb.ToString();
    }
    public static string encodeURIComponent(string s) => UriEncode(s, UriUnreserved);
    /// <summary><c>btoa(s)</c>: base64 of a Latin-1 string (a character above U+00FF is an InvalidCharacterError).</summary>
    public static string btoa(string s)
    {
        var bytes = new byte[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] > 0xFF)
                throw new JsError("Failed to execute 'btoa' on 'Window': The string to be encoded contains characters outside of the Latin1 range.") { name = "InvalidCharacterError" };
            bytes[i] = (byte)s[i];
        }
        return Convert.ToBase64String(bytes);
    }
    /// <summary><c>atob(s)</c>: the Latin-1 string of base64 data (forgiving: ASCII whitespace ignored, padding optional).</summary>
    public static string atob(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
        if (c is not (' ' or '\t' or '\n' or '\f' or '\r'))
            sb.Append(c);
        var t = sb.ToString();
        if (t.Length % 4 == 0 && t.EndsWith("=="))
            t = t[..^2];
        else if (t.Length % 4 == 0 && t.EndsWith('='))
            t = t[..^1];
        bool ok = t.Length % 4 != 1;
        foreach (var c in t)
        if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '+' or '/'))
        {
            ok = false;
            break;
        }
        if (!ok)
            throw new JsError("Failed to execute 'atob' on 'Window': The string to be decoded is not correctly encoded.") { name = "InvalidCharacterError" };
        t = t.PadRight(t.Length + (4 - t.Length % 4) % 4, '=');
        var bytes = Convert.FromBase64String(t);
        var chars = new char[bytes.Length];
        for (int i = 0; i < bytes.Length; i++)
            chars[i] = (char)bytes[i];
        return new string(chars);
    }
    public static string encodeURI(string s) => UriEncode(s, UriUnreserved + UriReserved);
    public static string decodeURIComponent(string s) => UriDecode(s, "");
    public static string decodeURI(string s) => UriDecode(s, UriReserved);

    private static double TI(double d) => double.IsNaN(d) ? 0 : Math.Truncate(d);
    private static int Clamp(double d, int n) => d <= 0 ? 0 : d >= n ? n : (int)d;
    private static string Str(string? s) => s ?? throw new JsError.TypeError("String.prototype method called on null or undefined");

    /// <summary><c>s.length</c>.</summary>
    public static double length(string s) => s.Length;

    /// <summary><c>s[i]</c>: the code unit as a 1-char string, or null (undefined) when out of range.</summary>
    public static string? at(string s, double i)
    {
        int k = (int)i;
        if (k == i && (uint)k < (uint)s.Length)
            return CharStr(s[k]);
        return null;
    }
    /// <summary><c>s.at(i)</c> (negative counts from the end).</summary>
    public static string? atRel(string s, double i)
    {
        double r = TI(i);
        double k = r >= 0 ? r : s.Length + r;
        return k >= 0 && k < s.Length ? CharStr(s[(int)k]) : null;
    }
    private static readonly string[] Ascii = Enumerable.Range(0, 128).Select(i => ((char)i).ToString()).ToArray();
    public static string CharStr(char c) => c < 128 ? Ascii[c] : c.ToString();

    public static string charAt(string s, double i = 0)
    {
        double k = TI(i);
        return k >= 0 && k < s.Length ? CharStr(s[(int)k]) : "";
    }
    public static double charCodeAt(string s, double i = 0)
    {
        double k = TI(i);
        return k >= 0 && k < s.Length ? s[(int)k] : double.NaN;
    }
    public static double? codePointAt(string s, double i = 0)
    {
        double k = TI(i);
        if (k < 0 || k >= s.Length)
            return null;
        int p = (int)k;
        char c = s[p];
        if (char.IsHighSurrogate(c) && p + 1 < s.Length && char.IsLowSurrogate(s[p + 1]))
            return char.ConvertToUtf32(c, s[p + 1]);
        return c;
    }

    public static string slice(string s, double start = 0, double end = double.PositiveInfinity)
    {
        int n = s.Length;
        double rs = TI(start), re = double.IsPositiveInfinity(end) ? n : TI(end);
        int a = rs < 0 ? (int)Math.Max(n + rs, 0) : (int)Math.Min(rs, n);
        int b = re < 0 ? (int)Math.Max(n + re, 0) : (int)Math.Min(re, n);
        return b > a ? s.Substring(a, b - a) : "";
    }
    public static string substring(string s, double start = 0, double end = double.PositiveInfinity)
    {
        int n = s.Length;
        int a = Clamp(TI(start), n), b = double.IsPositiveInfinity(end) ? n : Clamp(TI(end), n);
        if (a > b)
            (a, b) = (b, a);
        return s.Substring(a, b - a);
    }
    public static string substr(string s, double start = 0, double length = double.PositiveInfinity)
    {
        int n = s.Length;
        double rs = TI(start);
        int a = rs < 0 ? (int)Math.Max(n + rs, 0) : (int)Math.Min(rs, n);
        double l = double.IsPositiveInfinity(length) ? n : TI(length);
        int len = (int)Math.Min(Math.Max(l, 0), n - a);
        return len > 0 ? s.Substring(a, len) : "";
    }

    public static double indexOf(string s, string search, double from = 0)
    {
        int f = Clamp(TI(from), s.Length);
        return s.IndexOf(search, f, StringComparison.Ordinal);
    }
    public static double lastIndexOf(string s, string search, double from = double.PositiveInfinity)
    {
        double fp = double.IsNaN(from) ? double.PositiveInfinity : TI(from);
        int start = (int)Math.Min(Math.Max(fp, 0), s.Length);
        for (int i = Math.Min(start, s.Length - search.Length); i >= 0; i--)
            if (string.CompareOrdinal(s, i, search, 0, search.Length) == 0)
                return i;
        return -1;
    }
    public static bool includes(string s, string search, double from = 0) => indexOf(s, search, from) >= 0;
    public static bool startsWith(string s, string search, double pos = 0)
    {
        int p = Clamp(TI(pos), s.Length);
        return p + search.Length <= s.Length && string.CompareOrdinal(s, p, search, 0, search.Length) == 0;
    }
    public static bool endsWith(string s, string search, double endPos = double.PositiveInfinity)
    {
        int e = double.IsPositiveInfinity(endPos) ? s.Length : Clamp(TI(endPos), s.Length);
        int st = e - search.Length;
        return st >= 0 && string.CompareOrdinal(s, st, search, 0, search.Length) == 0;
    }

    /// <summary>JS toUpperCase: full Unicode case mapping (SpecialCasing: ß → SS, ﬀ → FF …), not .NET's simple one.</summary>
    public static string toUpperCase(string s)
    {
        bool ascii = true;
        foreach (var ch in s)
        if (ch > 0x7F)
        {
            ascii = false;
            break;
        }
        if (ascii)
            return s.ToUpperInvariant();
        var sb = new StringBuilder(s.Length + 4);
        foreach (var ch in s)
        {
            if (_upperSpecial.TryGetValue(ch, out var rep))
                sb.Append(rep);
            else
                sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }
    /// <summary>JS toLowerCase: İ → i̇, final sigma (Σ at the end of a word → ς).</summary>
    public static string toLowerCase(string s)
    {
        bool ascii = true;
        foreach (var ch in s)
        if (ch > 0x7F)
        {
            ascii = false;
            break;
        }
        if (ascii)
            return s.ToLowerInvariant();
        var sb = new StringBuilder(s.Length + 2);
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (ch == '\u0130')
            {
                sb.Append("i\u0307");
                continue;
            }
            if (ch == '\u03A3')
            {
                bool before = i > 0 && char.IsLetter(s[i - 1]);
                bool after = i + 1 < s.Length && char.IsLetter(s[i + 1]);
                sb.Append(before && !after ? '\u03C2' : '\u03C3');
                continue;
            }
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }
    private static readonly Dictionary<char, string> _upperSpecial = new()
    {
        ['\u00DF'] = "SS",
        ['\uFB00'] = "FF",
        ['\uFB01'] = "FI",
        ['\uFB02'] = "FL",
        ['\uFB03'] = "FFI",
        ['\uFB04'] = "FFL",
        ['\uFB05'] = "ST",
        ['\uFB06'] = "ST",
        ['\u0587'] = "\u0535\u0552",
        ['\uFB13'] = "\u0544\u0546",
        ['\uFB14'] = "\u0544\u0535",
        ['\uFB15'] = "\u0544\u053B",
        ['\uFB16'] = "\u054E\u0546",
        ['\uFB17'] = "\u0544\u053D",
        ['\u0149'] = "\u02BCN",
        ['\u0390'] = "\u0399\u0308\u0301",
        ['\u03B0'] = "\u03A5\u0308\u0301",
        ['\u01F0'] = "J\u030C",
        ['\u1E96'] = "H\u0331",
        ['\u1E97'] = "T\u0308",
        ['\u1E98'] = "W\u030A",
        ['\u1E99'] = "Y\u030A",
        ['\u1E9A'] = "A\u02BE",
    };
    public static string toLocaleUpperCase(string s) => s.ToUpperInvariant();
    public static string toLocaleLowerCase(string s) => s.ToLowerInvariant();
    public static string trim(string s) => JsNumber.TrimJs(s);
    public static string trimStart(string s)
    {
        int a = 0;
        while (a < s.Length && JsNumber.IsJsSpace(s[a]))
            a++;
        return s[a..];
    }
    public static string trimEnd(string s)
    {
        int b = s.Length;
        while (b > 0 && JsNumber.IsJsSpace(s[b - 1]))
            b--;
        return s[..b];
    }

    public static string padStart(string s, double maxLength, string fill = " ")
    {
        int n = (int)Math.Min(TI(maxLength), int.MaxValue);
        if (n <= s.Length || fill.Length == 0)
            return s;
        return Fill(n - s.Length, fill) + s;
    }
    public static string padEnd(string s, double maxLength, string fill = " ")
    {
        int n = (int)Math.Min(TI(maxLength), int.MaxValue);
        if (n <= s.Length || fill.Length == 0)
            return s;
        return s + Fill(n - s.Length, fill);
    }
    private static string Fill(int n, string pad)
    {
        var sb = new StringBuilder(n);
        while (sb.Length < n)
            sb.Append(pad);
        return sb.ToString(0, n);
    }

    public static string repeat(string s, double count)
    {
        double c = TI(count);
        if (c < 0 || double.IsInfinity(c))
            throw new JsError.RangeError("Invalid count value: " + JsNumber.ToString(count));
        if (c == 0 || s.Length == 0)
            return "";
        var sb = new StringBuilder(s.Length * (int)c);
        for (int i = 0; i < c; i++)
            sb.Append(s);
        return sb.ToString();
    }

    public static string concat(string s, params string[] more) => s + string.Concat(more);

    /// <summary><c>s.split(sep, limit)</c> with a string separator (undefined separator → [s]).</summary>
    public static JsArray<string> split(string s, string? sep, double limit = double.PositiveInfinity)
    {
        uint lim = double.IsPositiveInfinity(limit) ? uint.MaxValue : Js.ToUint32(limit);
        var r = new JsArray<string>();
        if (lim == 0)
            return r;
        if (sep == null)
        {
            r.push(s);
            return r;
        }
        if (sep.Length == 0)
        {
            for (int i = 0; i < s.Length && r.Count < lim; i++)
                r.push(CharStr(s[i]));
            return r;
        }
        if (s.Length == 0)
        {
            r.push(s);
            return r;
        }
        int p = 0;
        while (true)
        {
            int q = s.IndexOf(sep, p, StringComparison.Ordinal);
            if (q < 0)
                break;
            r.push(s.Substring(p, q - p));
            if (r.Count >= lim)
                return r;
            p = q + sep.Length;
        }
        r.push(s[p..]);
        return r;
    }

    /// <summary><c>s.replace(str, rep)</c>: first occurrence; <c>$&amp;</c>, <c>$`</c>, <c>$'</c>, <c>$$</c> expand.</summary>
    public static string replace(string s, string pattern, string replacement)
    {
        int i = s.IndexOf(pattern, StringComparison.Ordinal);
        if (i < 0)
            return s;
        return string.Concat(s.AsSpan(0, i), ExpandSimple(replacement, s, i, pattern), s.AsSpan(i + pattern.Length));
    }
    public static string replace(string s, string pattern, Func<string, string> fn)
    {
        int i = s.IndexOf(pattern, StringComparison.Ordinal);
        return i < 0 ? s : string.Concat(s.AsSpan(0, i), fn(pattern), s.AsSpan(i + pattern.Length));
    }
    public static string replace(string s, string pattern, Func<string, double, string> fn)
    {
        int i = s.IndexOf(pattern, StringComparison.Ordinal);
        return i < 0 ? s : string.Concat(s.AsSpan(0, i), fn(pattern, i), s.AsSpan(i + pattern.Length));
    }
    public static string replaceAll(string s, string pattern, string replacement)
    {
        var positions = AllPositions(s, pattern);
        if (positions.Count == 0)
            return s;
        var sb = new StringBuilder();
        int end = 0;
        foreach (var p in positions)
        {
            sb.Append(s, end, p - end);
            sb.Append(ExpandSimple(replacement, s, p, pattern));
            end = p + pattern.Length;
        }
        sb.Append(s, end, s.Length - end);
        return sb.ToString();
    }
    public static string replaceAll(string s, string pattern, Func<string, string> fn)
    {
        var positions = AllPositions(s, pattern);
        if (positions.Count == 0)
            return s;
        var sb = new StringBuilder();
        int end = 0;
        foreach (var p in positions)
        {
            sb.Append(s, end, p - end);
            sb.Append(fn(pattern));
            end = p + pattern.Length;
        }
        sb.Append(s, end, s.Length - end);
        return sb.ToString();
    }
    public static string replaceAll(string s, string pattern, Func<string, double, string> fn)
    {
        var positions = AllPositions(s, pattern);
        if (positions.Count == 0)
            return s;
        var sb = new StringBuilder();
        int end = 0;
        foreach (var p in positions)
        {
            sb.Append(s, end, p - end);
            sb.Append(fn(pattern, p));
            end = p + pattern.Length;
        }
        sb.Append(s, end, s.Length - end);
        return sb.ToString();
    }
    private static List<int> AllPositions(string s, string pattern)
    {
        var r = new List<int>();
        int adv = Math.Max(1, pattern.Length), p = s.IndexOf(pattern, 0, StringComparison.Ordinal);
        while (p >= 0)
        {
            r.Add(p);
            if (p + adv > s.Length)
                break;
            p = s.IndexOf(pattern, p + adv, StringComparison.Ordinal);
        }
        return r;
    }
    private static string ExpandSimple(string rep, string s, int pos, string match)
    {
        if (rep.IndexOf('$') < 0)
            return rep;
        var sb = new StringBuilder();
        for (int i = 0; i < rep.Length; i++)
        {
            char c = rep[i];
            if (c == '$' && i + 1 < rep.Length)
            {
                char d = rep[i + 1];
                if (d == '$')
                {
                    sb.Append('$');
                    i++;
                    continue;
                }
                if (d == '&')
                {
                    sb.Append(match);
                    i++;
                    continue;
                }
                if (d == '`')
                {
                    sb.Append(s, 0, pos);
                    i++;
                    continue;
                }
                if (d == '\'')
                {
                    sb.Append(s, pos + match.Length, s.Length - pos - match.Length);
                    i++;
                    continue;
                }
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static double localeCompare(string a, string b) => Math.Sign(string.Compare(a, b, CultureInfo.InvariantCulture, CompareOptions.None));
    public static string normalize(string s, string form = "NFC") => s.Normalize(form switch { "NFD" => NormalizationForm.FormD, "NFKC" => NormalizationForm.FormKC, "NFKD" => NormalizationForm.FormKD, _ => NormalizationForm.FormC });

    /// <summary><c>String.fromCharCode(...codes)</c>.</summary>
    public static string fromCharCode(params double[] codes)
    {
        if (codes.Length == 1)
            return CharStr((char)Js.ToUint32(codes[0]));
        var sb = new StringBuilder(codes.Length);
        foreach (var c in codes)
            sb.Append((char)(ushort)Js.ToUint32(c));
        return sb.ToString();
    }
    public static string fromCodePoint(params double[] cps)
    {
        var sb = new StringBuilder();
        foreach (var c in cps)
        {
            if (c < 0 || c > 0x10FFFF || c != Math.Floor(c))
                throw new JsError.RangeError("Invalid code point " + JsNumber.ToString(c));
            sb.Append(char.ConvertFromUtf32((int)c));
        }
        return sb.ToString();
    }

    /// <summary>String iteration (<c>for (const ch of s)</c>, <c>[...s]</c>): by code point (surrogate pairs stay together).</summary>
    public static IEnumerable<string> Iterate(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                yield return s.Substring(i, 2);
                i++;
            }
            else
                yield return CharStr(c);
        }
    }
    public static JsArray<string> Spread(string s) => new(Iterate(s));

    /// <summary><c>String.raw`…`</c>.</summary>
    public static string raw(JsTemplateStrings strs, params string[] subs)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < strs.raw.Count; i++)
        {
            sb.Append(strs.raw[i]);
            if (i < subs.Length && i + 1 < strs.raw.Count)
                sb.Append(subs[i]);
        }
        return sb.ToString();
    }
    /// <summary>String concatenation used by <c>+</c> chains and template literals.</summary>
    public static string Concat(string a, string b) => string.Concat(a, b);
}

/// <summary>The strings array a tagged template passes to its tag: the cooked strings, plus <c>raw</c>.</summary>
public sealed class JsTemplateStrings : JsArray<string>
{
    public readonly JsArray<string> raw;
    public JsTemplateStrings(string[] cooked, string[] raw) : base(cooked, true) => this.raw = new JsArray<string>(raw, true);
}

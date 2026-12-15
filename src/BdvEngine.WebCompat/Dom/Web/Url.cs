using System.Collections;
using System.Globalization;
using System.Text;
using BdvEngine.Js;

namespace BdvEngine.Dom;

/// <summary>
/// WHATWG <c>URL</c>: parsing against an optional base, the special schemes (http, https, ws, wss, ftp, file) with their
/// default ports, IPv4 / IPv6 hosts, dot-segment removal, the spec's percent-encode sets, and every component as a
/// settable property; <see cref="searchParams"/> is live in both directions.
/// <para>Deviations: hosts are lower-cased but not IDNA/punycode-converted (non-ASCII hosts stay as given, percent-decoded);
/// <c>blob:</c> URLs from <see cref="createObjectURL"/> resolve only inside this process.</para>
/// </summary>
public sealed class URL : IJsToString
{
    private string _scheme = "", _user = "", _pass = "";
    private string? _host;          // null = no host
    private int? _port;
    private List<string> _path = new();
    private string? _opaquePath;    // "cannot-be-a-base" URLs (mailto:, data:, javascript:)
    private string? _query, _fragment;
    private URLSearchParams? _params;

    private static readonly Dictionary<string, int?> Special = new() { ["ftp"] = 21, ["file"] = null, ["http"] = 80, ["https"] = 443, ["ws"] = 80, ["wss"] = 443 };
    private bool IsSpecial => Special.ContainsKey(_scheme);

    /// <summary><c>new URL(url, base?)</c> (TypeError "Invalid URL" when it does not parse).</summary>
    public URL(string url, string? @base = null)
    {
        URL? b = null;
        if (@base != null)
            b = TryParse(@base, null) ?? throw new JsError.TypeError($"Failed to construct 'URL': Invalid base URL");
        var u = TryParse(url, b) ?? throw new JsError.TypeError($"Failed to construct 'URL': Invalid URL");
        CopyFrom(u);
    }
    public URL(string url, URL @base) : this(url, @base.href) { }
    private URL()
    {
    }

    /// <summary><c>URL.canParse(url, base?)</c>.</summary>
    public static bool canParse(string url, string? @base = null)
    {
        URL? b = null;
        if (@base != null && (b = TryParse(@base, null)) == null)
            return false;
        return TryParse(url, b) != null;
    }
    /// <summary><c>URL.parse(url, base?)</c>: the URL, or null when it does not parse.</summary>
    public static URL? parse(string url, string? @base = null)
    {
        URL? b = null;
        if (@base != null && (b = TryParse(@base, null)) == null)
            return null;
        return TryParse(url, b);
    }

    // ── object URLs ─────────────────────────────────────────────────────────────────────────

    private static readonly Dictionary<string, object> _objectUrls = new();
    /// <summary><c>URL.createObjectURL(blob)</c>: a <c>blob:</c> URL that <see cref="resolveObjectURL"/> (and the DOM's
    /// image loader) maps back to the object.</summary>
    public static string createObjectURL(object obj)
    {
        var id = "blob:null/" + Guid.NewGuid().ToString();
        lock (_objectUrls)
            _objectUrls[id] = obj;
        return id;
    }
    public static void revokeObjectURL(string url)
    {
        lock (_objectUrls)
            _objectUrls.Remove(url);
    }
    /// <summary>The object behind a <c>blob:</c> URL from <see cref="createObjectURL"/> (null when unknown / revoked).</summary>
    public static object? resolveObjectURL(string url)
    {
        lock (_objectUrls)
            return _objectUrls.TryGetValue(url, out var o) ? o : null;
    }

    // ── components ──────────────────────────────────────────────────────────────────────────

    public string href
    {
        get => Serialize(excludeFragment: false);
        set
        {
            var u = TryParse(value, null) ?? throw new JsError.TypeError($"Failed to set the 'href' property on 'URL': Invalid URL '{value}'");
            CopyFrom(u);
        }
    }
    public string origin => _scheme switch
    {
        "http" or "https" or "ws" or "wss" or "ftp" => _scheme + "://" + host,
        "blob" => _opaquePath != null && TryParse(_opaquePath, null) is { } inner && inner._scheme is "http" or "https" ? inner.origin : "null",
        "file" => "file://",   // Chrome (the spec leaves file: origins opaque, "null")
        _ => "null",
    };
    public string protocol
    {
        get => _scheme + ":";
        set
        {
            var s = value.EndsWith(':') ? value[..^1] : value.Split(':')[0];
            if (s.Length == 0 || !char.IsAsciiLetter(s[0]) || s.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '+' or '-' or '.')))
                return;
            s = s.ToLowerInvariant();
            if (Special.ContainsKey(s) != IsSpecial)
                return;
            if (s == "file" && (_user.Length > 0 || _pass.Length > 0 || _port != null))
                return;
            if (_scheme == "file" && string.IsNullOrEmpty(_host))
                return;
            _scheme = s;
            if (_port != null && Special.TryGetValue(_scheme, out var dp) && dp == _port)
                _port = null;
        }
    }
    public string username
    {
        get => _user; set
        {
            if (_host is null or "" || _scheme == "file")
                return;
            _user = Encode(value, UserinfoSet);
        }
    }
    public string password
    {
        get => _pass; set
        {
            if (_host is null or "" || _scheme == "file")
                return;
            _pass = Encode(value, UserinfoSet);
        }
    }
    public string host
    {
        get => _host == null ? "" : _port != null ? _host + ":" + _port.Value.ToString(CultureInfo.InvariantCulture) : _host;
        set
        {
            if (_opaquePath != null)
                return;
            var p = new UrlParser(value, null) { StateOverride = UrlParser.State.Host, Url = this };
            p.ParseHostOverride(true);
        }
    }
    public string hostname
    {
        get => _host ?? "";
        set
        {
            if (_opaquePath != null)
                return;
            var p = new UrlParser(value, null) { StateOverride = UrlParser.State.Hostname, Url = this };
            p.ParseHostOverride(false);
        }
    }
    public string port
    {
        get => _port?.ToString(CultureInfo.InvariantCulture) ?? "";
        set
        {
            if (_host is null or "" || _scheme == "file")
                return;
            if (value.Length == 0)
            {
                _port = null;
                return;
            }
            int i = 0;
            while (i < value.Length && char.IsAsciiDigit(value[i]))
                i++;
            if (i == 0)
                return;
            if (!int.TryParse(value[..i], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n > 65535)
                return;
            _port = Special.TryGetValue(_scheme, out var dp) && dp == n ? null : n;
        }
    }
    public string pathname
    {
        get => _opaquePath ?? (_path.Count == 0 && !IsSpecial ? "" : "/" + string.Join("/", _path));
        set
        {
            if (_opaquePath != null)
                return;
            _path.Clear();
            var u = TryParse((IsSpecial ? "" : "") + value, this, pathOnly: true);
            if (u != null)
                _path = u._path;
        }
    }
    public string search
    {
        get => string.IsNullOrEmpty(_query) ? "" : "?" + _query;
        set
        {
            if (value.Length == 0)
            {
                _query = null;
                _params?.Reset("");
                return;
            }
            var s = value[0] == '?' ? value[1..] : value;
            _query = Encode(s, IsSpecial ? SpecialQuerySet : QuerySet);
            _params?.Reset(s);
        }
    }
    public string hash
    {
        get => string.IsNullOrEmpty(_fragment) ? "" : "#" + _fragment;
        set
        {
            if (value.Length == 0)
            {
                _fragment = null;
                return;
            }
            var s = value[0] == '#' ? value[1..] : value;
            _fragment = Encode(s, FragmentSet);
        }
    }
    /// <summary>The query as a live <see cref="URLSearchParams"/> (changes rewrite <see cref="search"/>).</summary>
    public URLSearchParams searchParams => _params ??= new URLSearchParams(this, _query ?? "");

    internal void SetQueryFromParams(string serialized) => _query = serialized.Length == 0 ? null : serialized;

    public string toString() => href;
    public string toJSON() => href;
    public override string ToString() => href;

    private string Serialize(bool excludeFragment)
    {
        var sb = new StringBuilder();
        sb.Append(_scheme).Append(':');
        if (_host != null)
        {
            sb.Append("//");
            if (_user.Length > 0 || _pass.Length > 0)
            {
                sb.Append(_user);
                if (_pass.Length > 0)
                    sb.Append(':').Append(_pass);
                sb.Append('@');
            }
            sb.Append(_host);
            if (_port != null)
                sb.Append(':').Append(_port.Value.ToString(CultureInfo.InvariantCulture));
        }
        if (_opaquePath != null)
            sb.Append(_opaquePath);
        else
        {
            if (_host == null && _path.Count > 1 && _path[0].Length == 0)
                sb.Append("/.");
            foreach (var seg in _path)
                sb.Append('/').Append(seg);
        }
        if (_query != null)
            sb.Append('?').Append(_query);
        if (!excludeFragment && _fragment != null)
            sb.Append('#').Append(_fragment);
        return sb.ToString();
    }

    private void CopyFrom(URL u)
    {
        _scheme = u._scheme;
        _user = u._user;
        _pass = u._pass;
        _host = u._host;
        _port = u._port;
        _path = new List<string>(u._path);
        _opaquePath = u._opaquePath;
        _query = u._query;
        _fragment = u._fragment;
        _params?.Reset(_query ?? "");
    }

    // ── percent-encode sets (WHATWG URL §1.3) ──────────────────────────────────────────────────

    internal static bool C0Set(int c) => c < 0x20 || c > 0x7E;
    internal static bool FragmentSet(int c) => C0Set(c) || c is ' ' or '"' or '<' or '>' or '`';
    internal static bool QuerySet(int c) => C0Set(c) || c is ' ' or '"' or '#' or '<' or '>';
    internal static bool SpecialQuerySet(int c) => QuerySet(c) || c == '\'';
    internal static bool PathSet(int c) => QuerySet(c) || c is '?' or '^' or '`' or '{' or '}';
    internal static bool UserinfoSet(int c) => PathSet(c) || c is '/' or ':' or ';' or '=' or '@' or (>= '[' and <= ']') or '|';
    internal static bool ComponentSet(int c) => UserinfoSet(c) || c is (>= '$' and <= '&') or '+' or ',';
    internal static bool FormSet(int c) => ComponentSet(c) || c is '!' or (>= '\'' and <= ')') or '~';

    /// <summary>UTF-8 percent-encode every code point in <paramref name="set"/> (lone surrogates become U+FFFD).</summary>
    internal static string Encode(string s, Func<int, bool> set, bool spaceAsPlus = false)
    {
        StringBuilder? sb = null;
        Span<byte> buf = stackalloc byte[4];
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            int cp = ch;
            int len = 1;
            if (char.IsHighSurrogate(ch) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                cp = char.ConvertToUtf32(ch, s[i + 1]);
                len = 2;
            }
            else if (char.IsSurrogate(ch))
                cp = 0xFFFD;
            if (spaceAsPlus && cp == ' ')
            {
                (sb ??= new StringBuilder(s, 0, i, s.Length + 8)).Append('+');
                continue;
            }
            if (!set(cp))
            {
                sb?.Append(s, i, len);
                i += len - 1;
                continue;
            }
            sb ??= new StringBuilder(s, 0, i, s.Length + 16);
            int n = new Rune(cp).EncodeToUtf8(buf);
            for (int k = 0; k < n; k++)
                sb.Append('%').Append("0123456789ABCDEF"[buf[k] >> 4]).Append("0123456789ABCDEF"[buf[k] & 15]);
            i += len - 1;
        }
        return sb?.ToString() ?? s;
    }

    /// <summary>Percent-decode to bytes, then UTF-8 decode (invalid sequences → U+FFFD).</summary>
    internal static string Decode(string s, bool plusAsSpace = false)
    {
        if (s.IndexOf('%') < 0 && !(plusAsSpace && s.IndexOf('+') >= 0))
            return s;
        var bytes = new List<byte>(s.Length);
        var tmp = new byte[4];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '%' && i + 2 < s.Length && IsHex(s[i + 1]) && IsHex(s[i + 2]))
            {
                bytes.Add((byte)(Hex(s[i + 1]) * 16 + Hex(s[i + 2])));
                i += 2;
                continue;
            }
            if (plusAsSpace && c == '+')
            {
                bytes.Add((byte)' ');
                continue;
            }
            if (c < 0x80)
            {
                bytes.Add((byte)c);
                continue;
            }
            int cp = c, len = 1;
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                cp = char.ConvertToUtf32(c, s[i + 1]);
                len = 2;
            }
            else if (char.IsSurrogate(c))
                cp = 0xFFFD;
            int n = new Rune(cp).EncodeToUtf8(tmp);
            for (int k = 0; k < n; k++)
                bytes.Add(tmp[k]);
            i += len - 1;
        }
        return new UTF8Encoding(false, false).GetString(bytes.ToArray());
    }
    private static bool IsHex(char c) => char.IsAsciiHexDigit(c);
    private static int Hex(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    // ── parser ──────────────────────────────────────────────────────────────────────────────

    internal static URL? TryParse(string input, URL? @base, bool pathOnly = false)
    {
        try
        {
            var p = new UrlParser(input, @base);
            if (pathOnly)
            {
                p.Url = new URL { _scheme = @base!._scheme, _host = @base._host };
                return p.ParsePathOnly();
            }
            return p.Parse();
        }
        catch (FormatException) { return null; }
    }

    /// <summary>The basic URL parser (a direct, slightly condensed port of the WHATWG state machine).</summary>
    internal sealed class UrlParser
    {
        public enum State
        {
            Scheme, Host, Hostname
        }
        private readonly string _in;
        private readonly URL? _base;
        public URL Url = new();
        public State? StateOverride;

        public UrlParser(string input, URL? @base)
        {
            // strip leading/trailing C0 control or space, remove all ASCII tab or newline
            int a = 0, b = input.Length;
            while (a < b && input[a] <= ' ')
                a++;
            while (b > a && input[b - 1] <= ' ')
                b--;
            var sb = new StringBuilder(b - a);
            for (int i = a; i < b; i++)
            if (input[i] is not ('\t' or '\n' or '\r'))
                sb.Append(input[i]);
            _in = sb.ToString();
            _base = @base;
        }

        private static FormatException Fail() => new("Invalid URL");

        public URL Parse()
        {
            string s = _in;
            int i = 0;
            // scheme
            if (s.Length > 0 && char.IsAsciiLetter(s[0]))
            {
                int j = 1;
                while (j < s.Length && (char.IsAsciiLetterOrDigit(s[j]) || s[j] is '+' or '-' or '.'))
                    j++;
                if (j < s.Length && s[j] == ':')
                {
                    Url._scheme = s[..j].ToLowerInvariant();
                    i = j + 1;
                    return AfterScheme(s, i);
                }
            }
            return NoScheme(s, 0);
        }

        private URL AfterScheme(string s, int i)
        {
            var u = Url;
            if (u._scheme == "file")
                return FileState(s, i);
            if (u.IsSpecial)
            {
                if (_base != null && _base._scheme == u._scheme && !(i + 1 < s.Length && IsSlash(s[i], true) && IsSlash(s[i + 1], true)))
                    return Relative(s, i);   // special relative or authority
                // special authority slashes: skip any slashes
                while (i < s.Length && IsSlash(s[i], true))
                    i++;
                return Authority(s, i);
            }
            if (i + 1 < s.Length + 1 && i < s.Length && s[i] == '/')
            {
                if (i + 1 < s.Length && s[i + 1] == '/')
                    return Authority(s, i + 2);
                return PathStart(s, i);
            }
            // opaque path
            int end = s.IndexOfAny(new[] { '?', '#' }, i);
            if (end < 0)
                end = s.Length;
            u._opaquePath = Encode(s[i..end], C0Set);
            return QueryAndFragment(s, end);
        }

        private URL NoScheme(string s, int i)
        {
            if (_base == null)
                throw Fail();
            if (_base._opaquePath != null)
            {
                if (s.Length > 0 && s[0] == '#')
                {
                    Url._scheme = _base._scheme;
                    Url._opaquePath = _base._opaquePath;
                    Url._query = _base._query;
                    Url._fragment = "";
                    Url._fragment = Encode(s[1..], FragmentSet);
                    return Url;
                }
                throw Fail();
            }
            Url._scheme = _base._scheme;
            if (_base._scheme == "file")
                return FileState(s, i);
            return Relative(s, i);
        }

        private URL Relative(string s, int i)
        {
            var u = Url;
            var b = _base!;
            u._scheme = b._scheme;
            bool special = u.IsSpecial;
            if (i >= s.Length)
            {
                CopyAuthority(b);
                u._path = new(b._path);
                u._query = b._query;
                return u;
            }
            char c = s[i];
            if (IsSlash(c, special))
            {
                if (i + 1 < s.Length && IsSlash(s[i + 1], special))
                    return Authority(s, i + 2);
                CopyAuthority(b);
                return PathStart(s, i);
            }
            CopyAuthority(b);
            if (c == '?')
            {
                u._path = new(b._path);
                return QueryAndFragment(s, i);
            }
            if (c == '#')
            {
                u._path = new(b._path);
                u._query = b._query;
                return QueryAndFragment(s, i);
            }
            u._path = new(b._path);
            if (u._path.Count > 0)
                u._path.RemoveAt(u._path.Count - 1);
            return PathStart(s, i, keepPath: true);
        }

        private void CopyAuthority(URL b)
        {
            Url._user = b._user;
            Url._pass = b._pass;
            Url._host = b._host;
            Url._port = b._port;
        }

        private static bool IsSlash(char c, bool special) => c == '/' || (special && c == '\\');

        private URL Authority(string s, int i)
        {
            var u = Url;
            bool special = u.IsSpecial;
            int end = i;
            while (end < s.Length && !(s[end] == '/' || (special && s[end] == '\\') || s[end] == '?' || s[end] == '#'))
                end++;
            string auth = s[i..end];
            int at = auth.LastIndexOf('@');
            if (at >= 0)
            {
                string ui = auth[..at];
                int colon = ui.IndexOf(':');
                u._user = Encode(colon < 0 ? ui : ui[..colon], UserinfoSet);
                u._pass = colon < 0 ? "" : Encode(ui[(colon + 1)..], UserinfoSet);
                auth = auth[(at + 1)..];
                if (auth.Length == 0)
                    throw Fail();
            }
            ParseHostPort(auth, special);
            return PathStart(s, end);
        }

        /// <summary>host[:port] for the authority (and the host / hostname setters).</summary>
        private void ParseHostPort(string auth, bool special, bool allowPort = true)
        {
            var u = Url;
            int colon = -1;
            bool inBrackets = false;
            for (int k = 0; k < auth.Length; k++)
            {
                if (auth[k] == '[')
                    inBrackets = true;
                else if (auth[k] == ']')
                    inBrackets = false;
                else if (auth[k] == ':' && !inBrackets)
                {
                    colon = k;
                    break;
                }
            }
            string h = colon < 0 ? auth : auth[..colon];
            if (h.Length == 0 && special)
                throw Fail();
            u._host = ParseHost(h, !special);
            if (colon >= 0 && allowPort)
            {
                string ps = auth[(colon + 1)..];
                if (ps.Length > 0)
                {
                    if (!ps.All(char.IsAsciiDigit))
                        throw Fail();
                    if (!long.TryParse(ps, NumberStyles.None, CultureInfo.InvariantCulture, out var pn) || pn > 65535)
                        throw Fail();
                    u._port = Special.TryGetValue(u._scheme, out var dp) && dp == pn ? null : (int)pn;
                }
            }
        }

        public void ParseHostOverride(bool withPort)
        {
            try
            {
                var u = Url;
                var s = _in;
                int end = 0;
                while (end < s.Length && !(s[end] is '/' or '?' or '#' || (u.IsSpecial && s[end] == '\\')))
                    end++;
                var part = s[..end];
                if (part.Length == 0)
                    return;
                var save = (u._host, u._port);
                try
                {
                    ParseHostPort(part, u.IsSpecial, withPort);
                }
                catch (FormatException) { (u._host, u._port) = save; }
            }
            catch (FormatException) { }
        }

        private static string ParseHost(string input, bool opaque)
        {
            if (input.StartsWith('['))
            {
                if (!input.EndsWith(']'))
                    throw Fail();
                return "[" + Ipv6(input[1..^1]) + "]";
            }
            if (opaque)
            {
                foreach (char c in input)
                if (c is '\0' or '\t' or '\n' or '\r' or ' ' or '#' or '/' or ':' or '<' or '>' or '?' or '@' or '[' or '\\' or ']' or '^' or '|')
                    throw Fail();
                return Encode(input, C0Set);
            }
            // Chrome keeps a space in a host as %20 (the spec rejects it)
            string domain = Decode(input).ToLowerInvariant().Replace(" ", "%20");
            if (domain.Length == 0)
                throw Fail();
            for (int k = 0; k < domain.Length; k++)
            {
                char c = domain[k];
                if (c == '%' && k + 2 < domain.Length && domain[k + 1] == '2' && domain[k + 2] == '0')
                {
                    k += 2;
                    continue;
                }
                if (c is '\0' or '\t' or '\n' or '\r' or ' ' or '#' or '%' or '/' or ':' or '<' or '>' or '?' or '@' or '[' or '\\' or ']' or '^' or '|' || c < 0x20 || c == 0x7F)
                    throw Fail();
            }
            if (EndsInNumber(domain))
                return Ipv4(domain);
            return domain;
        }

        private static bool EndsInNumber(string d)
        {
            var parts = d.Split('.').ToList();
            if (parts[^1].Length == 0)
            {
                if (parts.Count == 1)
                    return false;
                parts.RemoveAt(parts.Count - 1);
            }
            var last = parts[^1];
            if (last.Length > 0 && last.All(char.IsAsciiDigit))
                return true;
            return TryIpv4Number(last, out _);
        }

        private static bool TryIpv4Number(string s, out long v)
        {
            v = 0;
            if (s.Length == 0)
                return false;
            int radix = 10;
            if (s.Length >= 2 && s[0] == '0' && (s[1] is 'x' or 'X'))
            {
                s = s[2..];
                radix = 16;
            }
            else if (s.Length >= 2 && s[0] == '0')
            {
                s = s[1..];
                radix = 8;
            }
            if (s.Length == 0)
            {
                v = 0;
                return true;
            }
            foreach (char c in s)
            {
                int d = char.IsAsciiDigit(c) ? c - '0' : char.IsAsciiHexDigit(c) ? (c | 0x20) - 'a' + 10 : 99;
                if (d >= radix)
                    return false;
                v = v * radix + d;
                if (v > 0xFFFFFFFFL * 256)
                    v = 0xFFFFFFFFL * 256;
            }
            return true;
        }

        private static string Ipv4(string d)
        {
            var parts = d.Split('.').ToList();
            if (parts[^1].Length == 0 && parts.Count > 1)
                parts.RemoveAt(parts.Count - 1);
            if (parts.Count > 4)
                throw Fail();
            var nums = new List<long>();
            foreach (var p in parts)
            {
                if (!TryIpv4Number(p, out var n))
                    throw Fail();
                nums.Add(n);
            }
            for (int k = 0; k < nums.Count - 1; k++)
            if (nums[k] > 255)
                throw Fail();
            if (nums[^1] >= (long)Math.Pow(256, 5 - nums.Count))
                throw Fail();
            long ip = nums[^1];
            for (int k = 0; k < nums.Count - 1; k++)
                ip += nums[k] * (long)Math.Pow(256, 3 - k);
            return $"{(ip >> 24) & 255}.{(ip >> 16) & 255}.{(ip >> 8) & 255}.{ip & 255}";
        }

        private static string Ipv6(string s)
        {
            if (!System.Net.IPAddress.TryParse(s, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                throw Fail();
            var b = ip.GetAddressBytes();
            var words = new int[8];
            for (int k = 0; k < 8; k++)
                words[k] = b[2 * k] << 8 | b[2 * k + 1];
            // compress the first longest run (length ≥ 2) of zero pieces
            int bestStart = -1, bestLen = 1;
            for (int k = 0; k < 8;)
            {
                if (words[k] != 0)
                {
                    k++;
                    continue;
                }
                int st = k;
                while (k < 8 && words[k] == 0)
                    k++;
                if (k - st > bestLen)
                {
                    bestStart = st;
                    bestLen = k - st;
                }
            }
            var sb = new StringBuilder();
            for (int k = 0; k < 8; k++)
            {
                if (k == bestStart)
                {
                    sb.Append(k == 0 ? "::" : ":");
                    k += bestLen - 1;
                    continue;
                }
                sb.Append(words[k].ToString("x", CultureInfo.InvariantCulture));
                if (k < 7)
                    sb.Append(':');
            }
            return sb.ToString();
        }

        private URL FileState(string s, int i)
        {
            var u = Url;
            u._scheme = "file";
            u._host = "";
            if (i + 1 < s.Length && IsSlash(s[i], true) && IsSlash(s[i + 1], true))
            {
                i += 2;
                int end = i;
                while (end < s.Length && !(s[end] is '/' or '\\' or '?' or '#'))
                    end++;
                var h = s[i..end];
                if (IsWindowsDriveLetter(h))
                    return PathStart(s, i);
                u._host = h.Length == 0 ? "" : ParseHost(h, false);
                if (u._host == "localhost")
                    u._host = "";
                return PathStart(s, end);
            }
            if (_base != null && _base._scheme == "file")
            {
                u._host = _base._host;
                if (i >= s.Length)
                {
                    u._path = new(_base._path);
                    u._query = _base._query;
                    return u;
                }
                if (IsSlash(s[i], true))
                    return PathStart(s, i);
                if (s[i] == '?')
                {
                    u._path = new(_base._path);
                    return QueryAndFragment(s, i);
                }
                if (s[i] == '#')
                {
                    u._path = new(_base._path);
                    u._query = _base._query;
                    return QueryAndFragment(s, i);
                }
                u._path = new(_base._path);
                if (u._path.Count > 0)
                    u._path.RemoveAt(u._path.Count - 1);
                return PathStart(s, i, keepPath: true);
            }
            return PathStart(s, i);
        }

        private static bool IsWindowsDriveLetter(string s) => s.Length == 2 && char.IsAsciiLetter(s[0]) && s[1] is ':' or '|';

        public URL ParsePathOnly() => PathStart(_in, 0);

        private URL PathStart(string s, int i, bool keepPath = false)
        {
            var u = Url;
            bool special = u.IsSpecial;
            if (!keepPath)
                u._path = new();
            int end = i;
            while (end < s.Length && s[end] != '?' && s[end] != '#')
                end++;
            string p = s[i..end];
            if (p.Length > 0 && IsSlash(p[0], special))
                p = p[1..];
            else if (p.Length == 0 && !keepPath)
            {
                if (special)
                    u._path.Add("");
                return QueryAndFragment(s, end);
            }
            var segs = special ? p.Split('/', '\\') : p.Split('/');
            for (int k = 0; k < segs.Length; k++)
            {
                string seg = segs[k];
                bool last = k == segs.Length - 1;
                string low = seg.ToLowerInvariant();
                if (low is ".." or ".%2e" or "%2e." or "%2e%2e")
                {
                    if (u._path.Count > 0 && !(u._scheme == "file" && u._path.Count == 1 && IsNormalizedDrive(u._path[0])))
                        u._path.RemoveAt(u._path.Count - 1);
                    if (last)
                        u._path.Add("");
                    continue;
                }
                if (low is "." or "%2e")
                {
                    if (last)
                        u._path.Add("");
                    continue;
                }
                if (u._scheme == "file" && u._path.Count == 0 && IsWindowsDriveLetter(seg))
                    seg = seg[0] + ":";
                u._path.Add(Encode(seg, PathSet));
            }
            return QueryAndFragment(s, end);
        }
        private static bool IsNormalizedDrive(string s) => s.Length == 2 && char.IsAsciiLetter(s[0]) && s[1] == ':';

        private URL QueryAndFragment(string s, int i)
        {
            var u = Url;
            if (i < s.Length && s[i] == '?')
            {
                int end = s.IndexOf('#', i);
                if (end < 0)
                    end = s.Length;
                u._query = Encode(s[(i + 1)..end], u.IsSpecial ? SpecialQuerySet : QuerySet);
                i = end;
            }
            if (i < s.Length && s[i] == '#')
                u._fragment = Encode(s[(i + 1)..], FragmentSet);
            return u;
        }
    }
}

/// <summary>
/// WHATWG <c>URLSearchParams</c>: parse (<c>"?a=1&amp;b=2"</c>, a record / object, or a sequence of pairs), <c>get</c>,
/// <c>getAll</c>, <c>has</c>, <c>set</c>, <c>append</c>, <c>delete</c>, <c>sort</c>, <c>toString</c>
/// (application/x-www-form-urlencoded), <c>size</c>, iteration as [name, value] pairs.
/// <para><c>new URLSearchParams(location.search)</c> works: <see cref="Location.search"/> holds the command line's
/// <c>--key value</c> arguments (see <see cref="Location"/>).</para>
/// </summary>
public sealed class URLSearchParams : IEnumerable<JsArray<string>>, IJsToString
{
    private readonly List<(string name, string value)> _list = new();
    private readonly URL? _url;

    public URLSearchParams()
    {
    }
    /// <summary>From a query string (a leading '?' is ignored).</summary>
    public URLSearchParams(string? init)
    {
        if (init == null)
            return;
        Parse(init.StartsWith('?') ? init[1..] : init);
    }
    public URLSearchParams(URLSearchParams other)
    {
        _list.AddRange(other._list);
    }
    /// <summary>From a sequence of [name, value] pairs, a record (<c>{ a: '1' }</c>, a dictionary, an anonymous object) or
    /// another URLSearchParams.</summary>
    public URLSearchParams(object? init)
    {
        switch (init)
        {
            case null or JsNull:
                return;
            case string s:
                Parse(s.StartsWith('?') ? s[1..] : s);
                return;
            case URLSearchParams p:
                _list.AddRange(p._list);
                return;
            case IDictionary<string, string> d:
                foreach (var kv in d)
                    _list.Add((kv.Key, kv.Value));
                return;
            case IJsArray a:
                for (int i = 0; i < a.Count; i++)
                {
                    var pair = a.GetBoxed(i);
                    var items = pair is IJsArray pa ? Enumerable.Range(0, pa.Count).Select(pa.GetBoxed).ToList() : pair is IEnumerable e and not string ? e.Cast<object?>().ToList() : null;
                    if (items == null || items.Count != 2)
                        throw new JsError.TypeError("Failed to construct 'URLSearchParams': The provided value cannot be converted to a sequence.");
                    _list.Add((Js.Js.ToStr(items[0]), Js.Js.ToStr(items[1])));
                }
                return;
            case IJsObject o:
                {
                    var keys = new List<string>();
                    JsKeys.Own(o, keys);
                    foreach (var k in keys)
                    {
                        o.__tryGet(k, out var v);
                        _list.Add((k, Js.Js.ToStr(v)));
                    }
                    return;
                }
            case IDictionary dict:
                foreach (DictionaryEntry kv in dict)
                    _list.Add((Js.Js.ToStr(kv.Key), Js.Js.ToStr(kv.Value)));
                return;
            case IEnumerable seq:
                foreach (var pair in seq)
                {
                    var items = pair is IEnumerable e2 and not string ? e2.Cast<object?>().ToList() : null;
                    if (items == null || items.Count != 2)
                        throw new JsError.TypeError("Failed to construct 'URLSearchParams': The provided value cannot be converted to a sequence.");
                    _list.Add((Js.Js.ToStr(items[0]), Js.Js.ToStr(items[1])));
                }
                return;
            default:
                foreach (var p in init.GetType().GetProperties())
                if (p.GetIndexParameters().Length == 0)
                    _list.Add((p.Name, Js.Js.ToStr(p.GetValue(init))));
                foreach (var f in init.GetType().GetFields())
                    _list.Add((f.Name, Js.Js.ToStr(f.GetValue(init))));
                return;
        }
    }
    internal URLSearchParams(URL url, string query)
    {
        _url = url;
        Parse(query);
    }

    internal void Reset(string query)
    {
        _list.Clear();
        Parse(query.StartsWith('?') ? query[1..] : query);
    }

    private void Parse(string s)
    {
        foreach (var seq in s.Split('&'))
        {
            if (seq.Length == 0)
                continue;
            int eq = seq.IndexOf('=');
            string n = eq < 0 ? seq : seq[..eq], v = eq < 0 ? "" : seq[(eq + 1)..];
            _list.Add((URL.Decode(n, plusAsSpace: true), URL.Decode(v, plusAsSpace: true)));
        }
    }

    private void Update() => _url?.SetQueryFromParams(toString());

    public double size => _list.Count;
    public void append(string name, object? value)
    {
        _list.Add((name, Js.Js.ToStr(value)));
        Update();
    }
    /// <summary>Remove every pair named <paramref name="name"/> (with <paramref name="value"/>: only those pairs).</summary>
    public void delete(string name, object? value = null)
    {
        string? v = value == null ? null : Js.Js.ToStr(value);
        _list.RemoveAll(p => p.name == name && (v == null || p.value == v));
        Update();
    }
    /// <summary>The first value named <paramref name="name"/>, or null.</summary>
    public string? get(string name)
    {
        foreach (var p in _list)
        if (p.name == name)
            return p.value;
        return null;
    }
    public JsArray<string> getAll(string name) => new(_list.Where(p => p.name == name).Select(p => p.value));
    public bool has(string name, object? value = null)
    {
        string? v = value == null ? null : Js.Js.ToStr(value);
        foreach (var p in _list)
        if (p.name == name && (v == null || p.value == v))
            return true;
        return false;
    }
    /// <summary>Set the first pair named <paramref name="name"/> (removing the others), or append it.</summary>
    public void set(string name, object? value)
    {
        string v = Js.Js.ToStr(value);
        int first = _list.FindIndex(p => p.name == name);
        if (first < 0)
        {
            _list.Add((name, v));
            Update();
            return;
        }
        _list[first] = (name, v);
        for (int i = _list.Count - 1; i > first; i--)
        if (_list[i].name == name)
            _list.RemoveAt(i);
        Update();
    }
    /// <summary>Stable sort by name (UTF-16 code units).</summary>
    public void sort()
    {
        var sorted = _list.Select((p, i) => (p, i)).OrderBy(x => x.p.name, StringComparer.Ordinal).ThenBy(x => x.i).Select(x => x.p).ToList();
        _list.Clear();
        _list.AddRange(sorted);
        Update();
    }
    public void forEach(Action<string, string> fn)
    {
        foreach (var (n, v) in _list.ToArray())
            fn(v, n);
    }
    public void forEach(Action<string> fn)
    {
        foreach (var (_, v) in _list.ToArray())
            fn(v);
    }
    public IEnumerable<string> keys() => _list.Select(p => p.name).ToList();
    public IEnumerable<string> values() => _list.Select(p => p.value).ToList();
    public IEnumerable<JsArray<string>> entries() => _list.Select(p => JsArray<string>.Of(p.name, p.value)).ToList();
    public IEnumerator<JsArray<string>> GetEnumerator() => entries().GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>application/x-www-form-urlencoded serialisation (space → '+').</summary>
    public string toString() => string.Join("&", _list.Select(p => URL.Encode(p.name, URL.FormSet, spaceAsPlus: true) + "=" + URL.Encode(p.value, URL.FormSet, spaceAsPlus: true)));
    public override string ToString() => toString();
}

/// <summary>Base64 (<c>atob</c> / <c>btoa</c>, forgiving-base64 like the browser) and the Encoding API
/// (<c>TextEncoder</c> / <c>TextDecoder</c>).</summary>
public static class WebEncoding
{
    /// <summary><c>btoa(data)</c>: base64 of a "binary string" (InvalidCharacterError for code units above 0xFF).</summary>
    public static string btoa(string data)
    {
        var bytes = new byte[data.Length];
        for (int i = 0; i < data.Length; i++)
        {
            if (data[i] > 0xFF)
                throw new DOMException("Failed to execute 'btoa' on 'Window': The string to be encoded contains characters outside of the Latin1 range.", "InvalidCharacterError");
            bytes[i] = (byte)data[i];
        }
        return Convert.ToBase64String(bytes);
    }

    /// <summary><c>atob(data)</c>: forgiving-base64 decode to a "binary string" (whitespace ignored, padding optional;
    /// InvalidCharacterError otherwise).</summary>
    public static string atob(string data)
    {
        var bytes = ForgivingBase64(data) ?? throw new DOMException("Failed to execute 'atob' on 'Window': The string to be decoded is not correctly encoded.", "InvalidCharacterError");
        var sb = new StringBuilder(bytes.Length);
        foreach (var b in bytes)
            sb.Append((char)b);
        return sb.ToString();
    }

    internal static byte[]? ForgivingBase64(string data)
    {
        var sb = new StringBuilder(data.Length);
        foreach (char c in data)
        if (c is not (' ' or '\t' or '\n' or '\f' or '\r'))
            sb.Append(c);
        if (sb.Length % 4 == 0 && sb.Length > 0)
        {
            if (sb[^1] == '=')
            {
                sb.Length--;
                if (sb.Length > 0 && sb[^1] == '=')
                    sb.Length--;
            }
        }
        if (sb.Length % 4 == 1)
            return null;
        foreach (char c in sb.ToString())
        if (!(char.IsAsciiLetterOrDigit(c) || c is '+' or '/'))
            return null;
        // decode 6-bit groups; discard trailing bits (12 → 8, 18 → 16)
        var outp = new List<byte>(sb.Length * 3 / 4);
        int buffer = 0, bits = 0;
        foreach (char c in sb.ToString())
        {
            int v = c >= 'A' && c <= 'Z' ? c - 'A' : c >= 'a' && c <= 'z' ? c - 'a' + 26 : c >= '0' && c <= '9' ? c - '0' + 52 : c == '+' ? 62 : 63;
            buffer = (buffer << 6) | v;
            bits += 6;
            if (bits >= 8)
            {
                bits -= 8;
                outp.Add((byte)((buffer >> bits) & 0xFF));
            }
        }
        return outp.ToArray();
    }
}

/// <summary><c>new TextEncoder().encode(s)</c>: UTF-8 bytes as a <c>Uint8Array</c> (lone surrogates → U+FFFD).</summary>
public sealed class TextEncoder
{
    public string encoding => "utf-8";
    public BdvEngine.Three.Uint8Array encode(string? input = "") => new(new UTF8Encoding(false, false).GetBytes(input ?? ""));
    /// <summary><c>encodeInto(s, dest)</c>: as many whole code points as fit; <c>{ read, written }</c>.</summary>
    public TextEncoderEncodeIntoResult encodeInto(string source, BdvEngine.Three.Uint8Array destination)
    {
        int read = 0, written = 0;
        var enc = new UTF8Encoding(false, false);
        for (int i = 0; i < source.Length;)
        {
            int len = char.IsHighSurrogate(source[i]) && i + 1 < source.Length && char.IsLowSurrogate(source[i + 1]) ? 2 : 1;
            var bytes = enc.GetBytes(source.Substring(i, len));
            if (written + bytes.Length > destination.length)
                break;
            Array.Copy(bytes, 0, destination.array, written, bytes.Length);
            written += bytes.Length;
            read += len;
            i += len;
        }
        return new TextEncoderEncodeIntoResult { read = read, written = written };
    }
}

public sealed class TextEncoderEncodeIntoResult
{
    public double read, written;
}

/// <summary><c>new TextDecoder(label = 'utf-8', { fatal, ignoreBOM })</c>: utf-8, utf-16le / be, latin1 (windows-1252).</summary>
public sealed class TextDecoder
{
    private readonly Encoding _enc;
    private readonly List<byte> _pending = new();
    public string encoding
    {
        get;
    }
    public bool fatal
    {
        get;
    }
    public bool ignoreBOM
    {
        get;
    }

    public TextDecoder(string label = "utf-8", object? options = null)
    {
        fatal = Js.Js.Truthy(EventInitReader.Get(options, "fatal"));
        ignoreBOM = Js.Js.Truthy(EventInitReader.Get(options, "ignoreBOM"));
        string l = label.Trim().ToLowerInvariant();
        encoding = l switch
        {
            "utf-8" or "utf8" or "unicode-1-1-utf-8" => "utf-8",
            "utf-16le" or "utf-16" or "ucs-2" or "unicode" => "utf-16le",
            "utf-16be" => "utf-16be",
            "latin1" or "iso-8859-1" or "windows-1252" or "ascii" or "us-ascii" or "l1" => "windows-1252",
            _ => throw new JsError.RangeError($"Failed to construct 'TextDecoder': The encoding label provided ('{label}') is invalid."),
        };
        var fallback = fatal ? (DecoderFallback)DecoderFallback.ExceptionFallback : new DecoderReplacementFallback("\uFFFD");
        _enc = encoding switch
        {
            "utf-8" => Encoding.GetEncoding("utf-8", EncoderFallback.ReplacementFallback, fallback),
            "utf-16le" => Encoding.GetEncoding("utf-16LE", EncoderFallback.ReplacementFallback, fallback),
            "utf-16be" => Encoding.GetEncoding("utf-16BE", EncoderFallback.ReplacementFallback, fallback),
            _ => Encoding.Latin1,
        };
    }

    /// <summary>Decode bytes (<c>Uint8Array</c>, any typed array, <c>byte[]</c>); <c>{ stream: true }</c> keeps an incomplete
    /// trailing sequence for the next call.</summary>
    public string decode(object? input = null, object? options = null)
    {
        byte[] bytes = input switch
        {
            null => Array.Empty<byte>(),
            byte[] b => b,
            BdvEngine.Three.Uint8Array u8 => u8.array,
            BdvEngine.Three.TypedArray ta => ((StructuredClone.TypedNode)StructuredClone.ToTree(ta)!).Bytes,
            BdvEngine.Uint8ClampedArray ca => ca.Bytes,
            _ => throw new JsError.TypeError("Failed to execute 'decode' on 'TextDecoder': The provided value is not of type '(ArrayBuffer or ArrayBufferView)'."),
        };
        bool stream = Js.Js.Truthy(EventInitReader.Get(options, "stream"));
        _pending.AddRange(bytes);
        var all = _pending.ToArray();
        int usable = all.Length;
        if (stream && encoding == "utf-8")
            usable -= IncompleteUtf8Tail(all);
        else if (stream && encoding.StartsWith("utf-16"))
            usable -= usable % 2;
        var chunk = all[..usable];
        _pending.Clear();
        if (usable < all.Length)
            _pending.AddRange(all[usable..]);
        string s;
        if (encoding == "windows-1252")
            return Windows1252(chunk);
        try
        {
            s = _enc.GetString(chunk);
        }
        catch (DecoderFallbackException) { _pending.Clear(); throw new JsError.TypeError("Failed to execute 'decode' on 'TextDecoder': The encoded data was not valid."); }
        if (!ignoreBOM && s.Length > 0 && s[0] == '﻿' && encoding != "windows-1252")
            s = s[1..];
        return s;
    }

    /// <summary>windows-1252 (what the Encoding standard means by latin1 / iso-8859-1 / ascii): 0x80–0x9F map to € ‚ ƒ … .</summary>
    private static string Windows1252(byte[] b)
    {
        const string hi = "\u20AC\u0081\u201A\u0192\u201E\u2026\u2020\u2021\u02C6\u2030\u0160\u2039\u0152\u008D\u017D\u008F\u0090\u2018\u2019\u201C\u201D\u2022\u2013\u2014\u02DC\u2122\u0161\u203A\u0153\u009D\u017E\u0178";
        var sb = new StringBuilder(b.Length);
        foreach (var x in b)
            sb.Append(x >= 0x80 && x <= 0x9F ? hi[x - 0x80] : (char)x);
        return sb.ToString();
    }

    private static int IncompleteUtf8Tail(byte[] b)
    {
        for (int back = 1; back <= Math.Min(3, b.Length); back++)
        {
            byte c = b[^back];
            if ((c & 0xC0) == 0x80)
                continue;            // continuation byte
            int need = (c & 0xE0) == 0xC0 ? 2 : (c & 0xF0) == 0xE0 ? 3 : (c & 0xF8) == 0xF0 ? 4 : 1;
            return need > back ? back : 0;
        }
        return 0;
    }
}

using System.Globalization;
using System.Text;

namespace BdvEngine.Dom;

/// <summary>A forgiving HTML fragment parser for <c>innerHTML</c> / <c>insertAdjacentHTML</c>: tags with quoted / unquoted /
/// boolean attributes, text with character references, comments, void elements, raw-text elements (style, script,
/// textarea, title), the common implied end tags (p, li, option, tr, td / th, dt / dd) and SVG content (namespaced,
/// self-closing tags).</summary>
internal static class HtmlParser
{
    private static readonly HashSet<string> Void = new() { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr", "param" };
    private static readonly HashSet<string> RawText = new() { "script", "style", "textarea", "title" };
    private static readonly HashSet<string> ClosesP = new()
    {
        "address", "article", "aside", "blockquote", "details", "div", "dl", "fieldset", "figcaption", "figure", "footer", "form",
        "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "main", "menu", "nav", "ol", "p", "pre", "section", "table", "ul",
    };

    public static void ParseInto(Node parent, string html)
    {
        var doc = parent as Document ?? parent.OwnerDocOrSelf();
        var stack = new List<Node> { parent };
        Node Cur() => stack[^1];
        bool InSvg()
        {
            for (int k = stack.Count - 1; k >= 1; k--)
            if (stack[k] is SVGElement)
                return true;
            return parent is SVGElement;
        }
        int i = 0, n = html.Length;
        var text = new StringBuilder();
        void FlushText()
        {
            if (text.Length == 0)
                return;
            Cur().appendChild(doc.createTextNode(Decode(text.ToString())));
            text.Clear();
        }
        string? Local(Node n) => n is Element e ? e._local : n is DocumentFragment f && f._templateHost != null ? "template" : null;
        void PopTo(string tag)
        {
            for (int k = stack.Count - 1; k >= 1; k--)
                if (Local(stack[k]) == tag)
                {
                    stack.RemoveRange(k, stack.Count - k);
                    return;
                }
        }
        bool InScope(string tag)
        {
            for (int k = stack.Count - 1; k >= 1; k--)
            if (Local(stack[k]) == tag)
                return true;
            return false;
        }
        while (i < n)
        {
            char c = html[i];
            if (c != '<')
            {
                text.Append(c);
                i++;
                continue;
            }
            // comment
            if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
            {
                FlushText();
                int end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                string data = end < 0 ? html[(i + 4)..] : html[(i + 4)..end];
                Cur().appendChild(doc.createComment(data));
                i = end < 0 ? n : end + 3;
                continue;
            }
            if (i + 1 < n && html[i + 1] == '!')
            {
                // doctype / CDATA: skip
                int end = html.IndexOf('>', i);
                i = end < 0 ? n : end + 1;
                continue;
            }
            // end tag
            if (i + 1 < n && html[i + 1] == '/')
            {
                int j = i + 2;
                while (j < n && (char.IsLetterOrDigit(html[j]) || html[j] is '-' or ':' or '_'))
                    j++;
                string name = html[(i + 2)..j];
                int end = html.IndexOf('>', j);
                i = end < 0 ? n : end + 1;
                if (name.Length == 0)
                    continue;
                FlushText();
                bool svg = InSvg();
                string tag = svg ? name : name.ToLowerInvariant();
                if (tag == "p" && !InScope("p"))
                {
                    Cur().appendChild(doc.createElement("p"));
                    continue;
                }
                if (tag == "br")
                {
                    Cur().appendChild(doc.createElement("br"));
                    continue;
                }
                PopTo(tag);
                continue;
            }
            // start tag
            if (i + 1 < n && char.IsLetter(html[i + 1]))
            {
                int j = i + 1;
                while (j < n && !char.IsWhiteSpace(html[j]) && html[j] != '>' && html[j] != '/')
                    j++;
                string rawName = html[(i + 1)..j];
                bool svgCtx = InSvg() || rawName.Equals("svg", StringComparison.OrdinalIgnoreCase);
                string tag = svgCtx ? rawName : rawName.ToLowerInvariant();
                var attrs = new List<(string, string)>();
                bool selfClose = false;
                // attributes
                while (j < n)
                {
                    while (j < n && char.IsWhiteSpace(html[j]))
                        j++;
                    if (j >= n)
                        break;
                    if (html[j] == '>')
                    {
                        j++;
                        break;
                    }
                    if (html[j] == '/')
                    {
                        selfClose = true;
                        j++;
                        continue;
                    }
                    int a0 = j;
                    while (j < n && !char.IsWhiteSpace(html[j]) && html[j] is not ('=' or '>') && !(html[j] == '/' && j + 1 < n && html[j + 1] == '>'))
                        j++;
                    string an = html[a0..j];
                    while (j < n && char.IsWhiteSpace(html[j]))
                        j++;
                    string av = "";
                    if (j < n && html[j] == '=')
                    {
                        j++;
                        while (j < n && char.IsWhiteSpace(html[j]))
                            j++;
                        if (j < n && (html[j] == '"' || html[j] == '\''))
                        {
                            char q = html[j];
                            int e = html.IndexOf(q, j + 1);
                            if (e < 0)
                                e = n;
                            av = Decode(html[(j + 1)..e]);
                            j = Math.Min(n, e + 1);
                        }
                        else
                        {
                            int v0 = j;
                            while (j < n && !char.IsWhiteSpace(html[j]) && html[j] != '>')
                                j++;
                            av = Decode(html[v0..j]);
                        }
                    }
                    if (an.Length > 0)
                        attrs.Add((svgCtx ? an : an.ToLowerInvariant(), av));
                }
                i = j;
                FlushText();
                // implied end tags
                if (!svgCtx)
                {
                    if (ClosesP.Contains(tag) && InScope("p"))
                        PopTo("p");
                    if (tag == "li" && Cur() is Element { _local: "li" })
                        PopTo("li");
                    if (tag == "option" && Cur() is Element { _local: "option" })
                        PopTo("option");
                    if (tag is "dt" or "dd" && Cur() is Element { _local: "dt" or "dd" })
                        stack.RemoveAt(stack.Count - 1);
                    if (tag is "td" or "th" && Cur() is Element { _local: "td" or "th" })
                        stack.RemoveAt(stack.Count - 1);
                    if (tag == "tr")
                    {
                        if (Cur() is Element { _local: "td" or "th" })
                            stack.RemoveAt(stack.Count - 1);
                        if (Cur() is Element { _local: "tr" })
                            stack.RemoveAt(stack.Count - 1);
                    }
                }
                var el = svgCtx ? doc.CreateElementCore(tag, Element.SVG_NS) : doc.CreateElementCore(tag, Element.HTML_NS);
                foreach (var (an, av) in attrs)
                    el.setAttribute(an, av);
                Cur().appendChild(el);
                if (svgCtx ? selfClose : Void.Contains(tag))
                    continue;
                if (!svgCtx && RawText.Contains(tag))
                {
                    int end = html.IndexOf("</" + tag, i, StringComparison.OrdinalIgnoreCase);
                    string raw = end < 0 ? html[i..] : html[i..end];
                    if (raw.Length > 0)
                        el.appendChild(doc.createTextNode(tag is "textarea" or "title" ? Decode(raw) : raw));
                    if (end < 0)
                    {
                        i = n;
                    }
                    else
                    {
                        int gt = html.IndexOf('>', end);
                        i = gt < 0 ? n : gt + 1;
                    }
                    continue;
                }
                stack.Add(el is HTMLTemplateElement tpl ? tpl.content : el);   // a template's markup goes into its content
                continue;
            }
            text.Append(c);
            i++;
        }
        FlushText();
    }

    private static readonly Dictionary<string, string> Named = new()
    {
        ["amp"] = "&",
        ["lt"] = "<",
        ["gt"] = ">",
        ["quot"] = "\"",
        ["apos"] = "'",
        ["nbsp"] = " ",
        ["copy"] = "©",
        ["reg"] = "®",
        ["trade"] = "™",
        ["hellip"] = "…",
        ["mdash"] = "—",
        ["ndash"] = "–",
        ["middot"] = "·",
        ["bull"] = "•",
        ["times"] = "×",
        ["divide"] = "÷",
        ["deg"] = "°",
        ["plusmn"] = "±",
        ["laquo"] = "«",
        ["raquo"] = "»",
        ["lsquo"] = "‘",
        ["rsquo"] = "’",
        ["ldquo"] = "“",
        ["rdquo"] = "”",
        ["larr"] = "←",
        ["rarr"] = "→",
        ["uarr"] = "↑",
        ["darr"] = "↓",
        ["harr"] = "↔",
        ["thinsp"] = " ",
        ["ensp"] = " ",
        ["emsp"] = " ",
        ["zwj"] = "‍",
        ["zwnj"] = "‌",
        ["shy"] = "­",
        ["euro"] = "€",
        ["pound"] = "£",
        ["yen"] = "¥",
        ["cent"] = "¢",
        ["sect"] = "§",
        ["para"] = "¶",
        ["frac12"] = "½",
        ["frac14"] = "¼",
        ["frac34"] = "¾",
        ["sup2"] = "²",
        ["sup3"] = "³",
        ["infin"] = "∞",
        ["hearts"] = "♥",
        ["star"] = "☆",
        ["check"] = "✓",
        ["minus"] = "−",
    };

    public static string Decode(string s)
    {
        if (s.IndexOf('&') < 0)
            return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != '&')
            {
                sb.Append(s[i]);
                continue;
            }
            int semi = s.IndexOf(';', i + 1);
            if (semi > i + 1 && semi - i <= 32)
            {
                var name = s[(i + 1)..semi];
                if (name.StartsWith('#'))
                {
                    bool hex = name.Length > 1 && (name[1] == 'x' || name[1] == 'X');
                    if (int.TryParse(hex ? name[2..] : name[1..], hex ? NumberStyles.HexNumber : NumberStyles.Integer, CultureInfo.InvariantCulture, out int cp) && cp > 0 && cp <= 0x10FFFF)
                    {
                        sb.Append(char.ConvertFromUtf32(cp));
                        i = semi;
                        continue;
                    }
                }
                else if (Named.TryGetValue(name, out var v))
                {
                    sb.Append(v);
                    i = semi;
                    continue;
                }
            }
            sb.Append('&');
        }
        return sb.ToString();
    }
}

/// <summary>HTML fragment serialisation (<c>innerHTML</c> / <c>outerHTML</c> getters).</summary>
internal static class HtmlSerializer
{
    private static readonly HashSet<string> Void = new() { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr", "param" };

    public static string Inner(Node n)
    {
        var sb = new StringBuilder();
        for (var c = n._first; c != null; c = c._next)
            Write(sb, c, n);
        return sb.ToString();
    }

    public static string Outer(Element e)
    {
        var sb = new StringBuilder();
        Write(sb, e, e._parent);
        return sb.ToString();
    }

    private static void Write(StringBuilder sb, Node n, Node? parent)
    {
        switch (n)
        {
            case Element e:
                {
                    sb.Append('<').Append(e._local);
                    e.SyncAttrs();
                    foreach (var (k, v) in e._attrs)
                        sb.Append(' ').Append(k).Append("=\"").Append(EscapeAttr(v)).Append('"');
                    sb.Append('>');
                    if (e._ns == Element.HTML_NS && Void.Contains(e._local))
                        return;
                    for (var c = e._first; c != null; c = c._next)
                        Write(sb, c, e);
                    sb.Append("</").Append(e._local).Append('>');
                    break;
                }
            case Text t:
                if (parent is Element { _local: "style" or "script" })
                    sb.Append(t._data);
                else
                    sb.Append(EscapeText(t._data));
                break;
            case Comment cm:
                sb.Append("<!--").Append(cm._data).Append("-->");
                break;
        }
    }

    private static string EscapeText(string s)
    {
        if (s.IndexOfAny(new[] { '&', '<', '>', ' ' }) < 0)
            return s;
        return s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace(" ", "&nbsp;");
    }

    private static string EscapeAttr(string s)
    {
        if (s.IndexOfAny(new[] { '&', '"', ' ' }) < 0)
            return s;
        return s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace(" ", "&nbsp;");
    }
}

using System.Text;

namespace BdvEngine.Gui;

/// <summary>
/// [malleus-hud] Inline HTML markup → a <see cref="Box"/> tree: the native counterpart of setting a DOM element's
/// <c>innerHTML</c> with the small subset game UIs write in strings (<c>&lt;span class="lbl"&gt;Taken&lt;/span&gt; Bread
/// &lt;b&gt;×3&lt;/b&gt;</c>, <c>&lt;i&gt;…&lt;/i&gt;</c>, <c>&lt;br&gt;</c>, <c>&lt;div class="t"&gt;…&lt;/div&gt;</c>).
/// <code>
/// UiMarkup.Set(box, "&lt;span class=\"ini\"&gt;S&lt;/span&gt;atchel");   // replaces box's children / text
/// var b = UiMarkup.Build("div", "hud-note", html);                     // a new element
/// ui.Styles.AddCss(UiMarkup.UserAgentCss);                             // the browser defaults (b bold, i italic, div block…)
/// </code>
/// Every element becomes a Box whose <see cref="Box.TagName"/> is the tag (so type selectors such as
/// <c>.tx b</c> match) with its <c>class</c> attribute as <see cref="Box.Classes"/> and its <c>style</c> attribute as
/// inline style; text nodes become anonymous inline boxes (TagName "#text") carrying the text, laid out by the parent's
/// inline formatting context. Whitespace collapses as in HTML (runs → one space; whitespace-only nodes next to blocks
/// are dropped). <c>&lt;br&gt;</c> forces a line break. Entities: the named ones UIs use (amp lt gt quot apos nbsp
/// mdash ndash hellip laquo raquo middot times) and numeric <c>&amp;#…;</c> / <c>&amp;#x…;</c>.
/// A string with no '&lt;' and no '&amp;' sets <see cref="Box.Text"/> directly (no child boxes).
/// </summary>
public static class UiMarkup
{
    /// <summary>The user-agent defaults the markup relies on (add it to the sheet before your own rules).</summary>
    public const string UserAgentCss = @"
div, p, ul, ol, table, tr, form, section, header, footer, label.block { display: block; }
span, b, i, em, strong, small, u, s, a, sup, sub, label, code, kbd { display: inline; }
b, strong { font-weight: bold; }
h1, h2, h3, h4, h5, h6 { display: block; font-weight: bold; }
i, em { font-style: italic; }
li { display: list-item; }
ul, ol { margin: 1em 0; padding-left: 40px; }
ul { list-style-type: disc; }
ol { list-style-type: decimal; }
ul ul, ol ul { list-style-type: circle; }
ul ul ul, ul ol ul, ol ul ul, ol ol ul { list-style-type: square; }
ul ul, ul ol, ol ul, ol ol { margin-top: 0; margin-bottom: 0; }
button { display: inline-block; text-align: center; }
";   // [malleus-fonts] headings bold as Chrome's UA sheet (a face without a bold cut is emboldened, as Chrome does) · [malleus-glue] lists as Chrome's UA sheet: li is a list-item (its ::marker), ul / ol indent 40 px with 1em margins

    private static readonly HashSet<string> Void = new(StringComparer.Ordinal) { "br", "img", "hr", "input", "wbr" };
    private static readonly HashSet<string> BlockTags = new(StringComparer.Ordinal) { "div", "p", "ul", "ol", "li", "table", "tr", "td", "th", "section", "header", "footer", "hr", "h1", "h2", "h3", "h4" };

    /// <summary>True when <paramref name="s"/> holds markup (a tag or an entity).</summary>
    public static bool IsMarkup(string? s) => s != null && (s.IndexOf('<') >= 0 || s.IndexOf('&') >= 0);

    /// <summary>A new element <paramref name="tag"/> with <paramref name="classes"/> and <paramref name="html"/> content.</summary>
    public static Box Build(string tag, string? classes, string? html = null)
    {
        var b = new Box { TagName = tag };
        if (!string.IsNullOrEmpty(classes))
            b.Classes = classes;
        if (html != null)
            Set(b, html);
        return b;
    }

    /// <summary>Replace <paramref name="box"/>'s content (children and text) with <paramref name="html"/>.</summary>
    public static void Set(Box box, string? html)
    {
        for (int i = box.Children.Count - 1; i >= 0; i--)
        if (box.Children[i] is not Box { Generated: true })
            box.Children[i].RemoveFromParent();
        box.Text = null;
        if (string.IsNullOrEmpty(html))
            return;
        if (!IsMarkup(html))
        {
            box.Text = html;
            return;
        }
        var p = new Parser(html);
        p.ParseInto(box, null);
        Normalize(box);
    }

    /// <summary>Append <paramref name="html"/> to <paramref name="box"/>'s children.</summary>
    public static void Append(Box box, string html)
    {
        if (!string.IsNullOrEmpty(box.Text) && box.Children.Count == 0)
        {
            var t = box.Text;
            box.Text = null;
            box.Add(TextRun(t));
        }
        var p = new Parser(html);
        p.ParseInto(box, null);
        Normalize(box);
    }

    /// <summary>The plain text of markup (tags dropped, entities decoded, &lt;br&gt; → newline).</summary>
    public static string Plain(string html)
    {
        if (!IsMarkup(html))
            return html;
        var sb = new StringBuilder(html.Length);
        for (int i = 0; i < html.Length; i++)
        {
            char c = html[i];
            if (c == '<')
            {
                int j = html.IndexOf('>', i);
                if (j < 0)
                    break;
                var tag = html[(i + 1)..j].Trim().ToLowerInvariant();
                if (tag.StartsWith("br"))
                    sb.Append('\n');
                i = j;
                continue;
            }
            if (c == '&' && Entity(html, i, out var rep, out int len))
            {
                sb.Append(rep);
                i += len - 1;
                continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>An anonymous inline text run.</summary>
    public static Box TextRun(string text)
    {
        // a DOM text node: inline, styled only by inheritance (no selector can reach it — '#text' in a sheet is an id selector)
        var b = new Box { TagName = "#text", Text = text, Pickable = false };
        b.Style.Display = UiDisplay.Inline;
        return b;
    }

    // ── parsing ──

    private sealed class Parser
    {
        private readonly string _s;
        private int _i;
        public Parser(string s)
        {
            _s = s;
        }

        /// <summary>Parse children into <paramref name="parent"/> until the closing tag <paramref name="close"/> (or the end).</summary>
        public void ParseInto(Box parent, string? close)
        {
            var text = new StringBuilder();
            void FlushText()
            {
                if (text.Length == 0)
                    return;
                parent.Add(TextRun(text.ToString()));
                text.Clear();
            }
            while (_i < _s.Length)
            {
                char c = _s[_i];
                if (c == '<')
                {
                    if (_i + 3 < _s.Length && _s[_i + 1] == '!' && _s[_i + 2] == '-' && _s[_i + 3] == '-')
                    {
                        int e = _s.IndexOf("-->", _i + 4, StringComparison.Ordinal);
                        _i = e < 0 ? _s.Length : e + 3;
                        continue;
                    }
                    int end = _s.IndexOf('>', _i);
                    if (end < 0)
                    {
                        text.Append(_s, _i, _s.Length - _i);
                        _i = _s.Length;
                        break;
                    }
                    string inner = _s[(_i + 1)..end];
                    _i = end + 1;
                    if (inner.StartsWith('/'))
                    {
                        string name = inner[1..].Trim().ToLowerInvariant();
                        FlushText();
                        if (close == null || name == close)
                            return;   // our close tag (or a stray one: end this level)
                        continue;
                    }
                    bool selfClose = inner.EndsWith('/');
                    if (selfClose)
                        inner = inner[..^1];
                    var (tag, attrs) = Tag(inner);
                    if (tag.Length == 0)
                        continue;
                    FlushText();
                    if (tag == "br")
                    {
                        parent.Add(new Box { TagName = "br", Pickable = false }.Css("display: block; height: 0px"));
                        continue;
                    }
                    var el = new Box { TagName = tag };
                    foreach (var (k, v) in attrs)
                    {
                        if (k == "class")
                            el.Classes = v;
                        else if (k == "style")
                            el.Style.AddCss(v);
                        else if (k == "id")
                            el.Name = v;
                        else if (k == "title")
                            el.TooltipText = v;
                        else
                            el.SetAttr(k, v);
                    }
                    parent.Add(el);
                    if (!selfClose && !Void.Contains(tag))
                        ParseInto(el, tag);
                    continue;
                }
                if (c == '&' && Entity(_s, _i, out var rep, out int len))
                {
                    text.Append(rep);
                    _i += len;
                    continue;
                }
                text.Append(c);
                _i++;
            }
            FlushText();
        }

        private static (string Tag, List<(string, string)> Attrs) Tag(string inner)
        {
            int k = 0;
            while (k < inner.Length && !char.IsWhiteSpace(inner[k]))
                k++;
            string tag = inner[..k].ToLowerInvariant();
            var attrs = new List<(string, string)>();
            while (k < inner.Length)
            {
                while (k < inner.Length && char.IsWhiteSpace(inner[k]))
                    k++;
                int ns = k;
                while (k < inner.Length && inner[k] != '=' && !char.IsWhiteSpace(inner[k]))
                    k++;
                if (k == ns)
                {
                    k++;
                    continue;
                }
                string name = inner[ns..k].ToLowerInvariant();
                while (k < inner.Length && char.IsWhiteSpace(inner[k]))
                    k++;
                if (k < inner.Length && inner[k] == '=')
                {
                    k++;
                    while (k < inner.Length && char.IsWhiteSpace(inner[k]))
                        k++;
                    string val;
                    if (k < inner.Length && (inner[k] == '"' || inner[k] == '\''))
                    {
                        char q = inner[k++];
                        int vs = k;
                        while (k < inner.Length && inner[k] != q)
                            k++;
                        val = inner[vs..Math.Min(k, inner.Length)];
                        k++;
                    }
                    else
                    {
                        int vs = k;
                        while (k < inner.Length && !char.IsWhiteSpace(inner[k]))
                            k++;
                        val = inner[vs..k];
                    }
                    attrs.Add((name, Plain(val)));
                }
                else
                    attrs.Add((name, ""));
            }
            return (tag, attrs);
        }
    }

    private static bool Entity(string s, int i, out string rep, out int len)
    {
        rep = "";
        len = 0;
        int semi = s.IndexOf(';', i);
        if (semi < 0 || semi - i > 10)
            return false;
        var e = s[(i + 1)..semi];
        len = semi - i + 1;
        if (e.Length > 1 && e[0] == '#')
        {
            int code;
            bool ok = e[1] is 'x' or 'X' ? int.TryParse(e[2..], System.Globalization.NumberStyles.HexNumber, null, out code) : int.TryParse(e[1..], out code);
            if (!ok || code < 0 || code > 0x10FFFF)
                return false;
            rep = char.ConvertFromUtf32(code);
            return true;
        }
        string? r = e switch
        {
            "amp" => "&",
            "lt" => "<",
            "gt" => ">",
            "quot" => "\"",
            "apos" => "'",
            "nbsp" => " ",
            "mdash" => "—",
            "ndash" => "–",
            "hellip" => "…",
            "laquo" => "«",
            "raquo" => "»",
            "middot" => "·",
            "times" => "×",
            "rsquo" => "’",
            "lsquo" => "‘",
            "rdquo" => "”",
            "ldquo" => "“",
            "para" => "¶",
            "sect" => "§",
            "dagger" => "†",
            "copy" => "©",
            _ => null,
        };
        if (r == null)
            return false;
        rep = r;
        return true;
    }

    /// <summary>HTML whitespace collapsing over the built tree: runs of whitespace → one space; whitespace-only runs
    /// between / around block-level children are dropped; leading / trailing spaces of a block's inline content trimmed.</summary>
    private static void Normalize(Box box)
    {
        var kids = box.Children;
        for (int i = 0; i < kids.Count; i++)
        {
            if (kids[i] is not Box b)
                continue;
            if (b.TagName == "#text")
                b.Text = Collapse(b.Text ?? "");
            else if (b.Children.Count > 0)
                Normalize(b);
        }
        for (int i = kids.Count - 1; i >= 0; i--)
        {
            if (kids[i] is not Box { TagName: "#text" } t || !string.IsNullOrWhiteSpace(t.Text))
                continue;
            bool prevBlock = i == 0 || IsBlock(kids[i - 1]);
            bool nextBlock = i == kids.Count - 1 || IsBlock(kids[i + 1]);
            if (prevBlock || nextBlock)
                t.RemoveFromParent();
        }
        // trim the edges of each line of inline content (after a block boundary)
        for (int i = 0; i < kids.Count; i++)
        {
            if (kids[i] is not Box { TagName: "#text" } t || string.IsNullOrEmpty(t.Text))
                continue;
            if (i == 0 || IsBlock(kids[i - 1]))
                t.Text = t.Text!.TrimStart(' ');
            if (i == kids.Count - 1 || IsBlock(kids[i + 1]))
                t.Text = t.Text!.TrimEnd(' ');
        }
        // a box with a single text child and no other content: the text becomes the box's own text (cheaper, and
        // identical: an anonymous run inherits everything from its parent)
        if (kids.Count == 1 && kids[0] is Box { TagName: "#text" } only && string.IsNullOrEmpty(box.Text))
        {
            box.Text = only.Text;
            only.RemoveFromParent();
        }
    }

    private static bool IsBlock(Element e) => e is Box b && b.TagName != null && (BlockTags.Contains(b.TagName) || b.TagName == "br");

    private static string Collapse(string s)
    {
        if (s.Length == 0)
            return s;
        var sb = new StringBuilder(s.Length);
        bool ws = false;
        foreach (char c in s)
        {
            if (c is ' ' or '\n' or '\t' or '\r')
            {
                if (!ws)
                    sb.Append(' ');
                ws = true;
            }
            else
            {
                sb.Append(c);
                ws = false;
            }
        }
        return sb.ToString();
    }
}

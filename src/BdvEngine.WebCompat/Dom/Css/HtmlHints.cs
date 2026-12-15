using System.Globalization;

namespace BdvEngine.Dom.Css;

/// <summary>[dom-layout] HTML presentational hints of the table family, as Chrome maps them into the cascade (author level,
/// specificity 0, before every author rule, like <see cref="StyleEngine"/>'s SVG presentation attributes):
/// <c>&lt;table width height border cellspacing cellpadding bgcolor align&gt;</c>, <c>&lt;td/th width height nowrap
/// bgcolor align valign&gt;</c>, <c>&lt;tr/tbody/thead/tfoot align valign bgcolor height&gt;</c>, <c>&lt;col/colgroup width
/// align valign&gt;</c>. The cells of a table with <c>border</c> / <c>cellpadding</c> get the table's cell border / padding.</summary>
internal static class HtmlHints
{
    private static readonly Dictionary<string, List<Declaration>> _cache = new();

    /// <summary>The longhand declarations of <c>name: value</c> (shorthands expanded), shared.</summary>
    private static List<Declaration> Decls(string name, string value)
    {
        string key = name + ":" + value;
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var d))
                return d;
            d = new List<Declaration>();
            Shorthand.Expand(name, value, false, d);
            if (_cache.Count > 4096)
                _cache.Clear();
            _cache[key] = d;
            return d;
        }
    }

    /// <summary>HTML "rules for parsing dimension values": a length in px, or a percentage (null when invalid / ≤ 0 for
    /// <paramref name="positive"/>).</summary>
    private static string? Dimension(string? v, bool positive = false)
    {
        if (v == null)
            return null;
        v = v.Trim();
        int i = 0;
        while (i < v.Length && char.IsDigit(v[i]))
            i++;
        if (i < v.Length && v[i] == '.')
        {
            i++;
            while (i < v.Length && char.IsDigit(v[i]))
                i++;
        }
        if (i == 0)
            return null;
        if (!double.TryParse(v[..i].TrimEnd('.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            return null;
        if (positive && n <= 0)
            return null;
        bool pct = i < v.Length && v[i] == '%';
        return n.ToString(CultureInfo.InvariantCulture) + (pct ? "%" : "px");
    }

    private static int? Integer(string? v)
    {
        if (v == null)
            return null;
        v = v.Trim();
        int i = 0;
        while (i < v.Length && char.IsDigit(v[i]))
            i++;
        return i == 0 ? null : int.TryParse(v[..i], out var n) ? n : null;
    }

    private static string? Align(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "left" => "left",
        "right" => "right",
        "center" or "middle" => "center",
        "justify" => "justify",
        _ => null,
    };

    private static string? VAlign(string? v) => v?.Trim().ToLowerInvariant() switch
    {
        "top" => "top",
        "middle" => "middle",
        "bottom" => "bottom",
        "baseline" => "baseline",
        _ => null,
    };

    private static HTMLElement? TableOf(Element e)
    {
        for (var p = e._parent as Element; p != null; p = p._parent as Element)
            if (p is HTMLElement { _local: "table" } t)
                return t;
        return null;
    }

    /// <summary>The presentational-hint declarations of <paramref name="e"/> (null for most elements).</summary>
    internal static List<Declaration>? Of(Element e)
    {
        if (e is not HTMLElement h || e._attrs.Count == 0 && h._local is not ("td" or "th"))
            return null;
        List<Declaration>? list = null;
        void Add(string name, string? value)
        {
            if (value != null)
                (list ??= new()).AddRange(Decls(name, value));
        }
        switch (h._local)
        {
            case "table":
                {
                    Add("width", Dimension(e.getAttribute("width"), positive: true));
                    Add("height", Dimension(e.getAttribute("height"), positive: true));
                    if (e.getAttribute("bgcolor") is string bg)
                        Add("background-color", bg.Trim());
                    if (Integer(e.getAttribute("cellspacing")) is int cs)
                        Add("border-spacing", cs + "px");
                    if (e.getAttribute("border") is string b)
                    {
                        int w = Integer(b) ?? 1;
                        Add("border-width", w + "px");
                        if (w > 0)
                            Add("border-style", "outset");
                    }
                    switch (e.getAttribute("align")?.Trim().ToLowerInvariant())
                    {
                        case "center":
                            Add("margin-left", "auto");
                            Add("margin-right", "auto");
                            break;
                        case "left":
                            Add("float", "left");
                            break;
                        case "right":
                            Add("float", "right");
                            break;
                    }
                    break;
                }
            case "td":
            case "th":
                {
                    Add("width", Dimension(e.getAttribute("width"), positive: true));
                    Add("height", Dimension(e.getAttribute("height"), positive: true));
                    if (e.hasAttribute("nowrap"))
                        Add("white-space", "nowrap");
                    if (e.getAttribute("bgcolor") is string bg)
                        Add("background-color", bg.Trim());
                    Add("text-align", Align(e.getAttribute("align")));
                    Add("vertical-align", VAlign(e.getAttribute("valign")));
                    // the table's cell hints
                    if (TableOf(e) is { } t)
                    {
                        if (Integer(t.getAttribute("cellpadding")) is int cp)
                            Add("padding", cp + "px");
                        if (t.getAttribute("border") is string tb && (Integer(tb) ?? 1) > 0)
                        {
                            Add("border-width", "1px");
                            Add("border-style", "inset");
                            Add("border-color", "inherit");
                        }
                    }
                    break;
                }
            case "tr":
            case "tbody":
            case "thead":
            case "tfoot":
                Add("text-align", Align(e.getAttribute("align")));
                Add("vertical-align", VAlign(e.getAttribute("valign")));
                if (e.getAttribute("bgcolor") is string rbg)
                    Add("background-color", rbg.Trim());
                if (h._local == "tr")
                    Add("height", Dimension(e.getAttribute("height"), positive: true));
                break;
            case "col":
            case "colgroup":
                Add("width", Dimension(e.getAttribute("width"), positive: true));
                Add("text-align", Align(e.getAttribute("align")));
                Add("vertical-align", VAlign(e.getAttribute("valign")));
                break;
            case "img":
                // [dom-fixes] HTML "maps to the dimension property": <img width height> are CSS width / height hints (so
                // box-sizing / borders / padding apply to them like to CSS sizes, as in Chrome), not the natural size
                Add("width", Dimension(e.getAttribute("width")));
                Add("height", Dimension(e.getAttribute("height")));
                break;
            default:
                return null;
        }
        return list;
    }

    /// <summary>Does attribute <paramref name="name"/> of <paramref name="e"/> feed presentational hints (0 no, 1 its own
    /// style, 2 its subtree's — a table's cellpadding / border reach its cells)? colspan / rowspan / span change the table
    /// grid (layout only).</summary>
    internal static int Affects(Element e, string name)
    {
        if (e is not HTMLElement h)
            return 0;
        switch (h._local)
        {
            case "table":
                return name is "cellpadding" or "border" ? 2 : name is "width" or "height" or "bgcolor" or "cellspacing" or "align" ? 1 : 0;
            case "td":
            case "th":
                if (name is "colspan" or "rowspan")
                {
                    Layout.LayoutEngine.TableStructureChanged(e);
                    return 0;
                }
                return name is "width" or "height" or "nowrap" or "bgcolor" or "align" or "valign" ? 1 : 0;
            case "tr":
            case "tbody":
            case "thead":
            case "tfoot":
                return name is "align" or "valign" or "bgcolor" or "height" ? 1 : 0;
            case "col":
            case "colgroup":
                if (name == "span")
                {
                    Layout.LayoutEngine.TableStructureChanged(e);
                    return 0;
                }
                return name is "width" or "align" or "valign" ? 1 : 0;
            case "img":
                return name is "width" or "height" ? 1 : 0;   // [dom-fixes]
        }
        return 0;
    }
}

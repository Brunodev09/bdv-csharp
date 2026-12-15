using System.Text.Json.Nodes;
using BdvEngine.Dom;

namespace BdvEngine.Editor;

/// <summary>
/// <c>/editor/elements/*</c>: the Elements view over HTTP (agents, gates). Main thread, JSON out. Edits go through the
/// editor's undo stack (<c>/editor/undo</c>, <c>/editor/redo</c>). Routes that take <c>selector=</c> select that element
/// first; without it they act on the current selection.
/// </summary>
internal static class ElementsApi
{
    public const string Help =
        "status | tree?selector=&depth=3&limit=400 | select?selector= or ?x=&y=[&hit=1][&focus=1][&tab=styles|computed|attributes] | inspect[?selector=][&props=a,b][&all=0][&rules=1] | " +
        "style?name=&value=[&important=1][&enabled=0|1] (empty value removes) | attr?name=&value= [&remove=1 | &rename=new] | text?value= | reset | " +
        "copy?as=css|ts[&all=1] | changes | highlight?selector= | ?x=&y= | ?selected=1 | ?off=1 | pick?on=1|0 | search?q=&limit= | hits?x=&y= | state[?reload=1]";

    public static void Register(ElementsPanel p)
        => EditorApiRoutes.Register("elements", (_, cmd, q) =>
        {
            using var page = new PageScope(p.Shell);
            return Handle(p, cmd, q);
        }, Help);

    private static string? Q(IDictionary<string, string> q, string k) => EditorApiRoutes.Q(q, k);

    private static Document Doc() => ElementsDom.Doc is { documentElement: not null } d ? d : throw new ArgumentException("no web page is running (the Elements view works on tsnet web games)");

    /// <summary>The element <c>selector=</c> names (selected), else the selection.</summary>
    private static Element Target(ElementsPanel p, IDictionary<string, string> q)
    {
        var doc = Doc();
        if (Q(q, "selector") is { Length: > 0 } sel)
        {
            var el = ElementsDom.Query(doc, sel) ?? throw new ArgumentException($"no element matches '{sel}'");
            p.Select(el);
            return el;
        }
        p.Reacquire(doc, now: true);
        return p.Selected ?? throw new ArgumentException("no element selected (pass selector=, or select?selector= first)");
    }

    private static JsonObject Handle(ElementsPanel p, string cmd, IDictionary<string, string> q)
    {
        switch (cmd)
        {
            case "" or "status":
                {
                    var o = new JsonObject { ["web"] = ElementsDom.Doc != null, ["panelOpen"] = p.Open, ["pick"] = p.Picking };
                    if (ElementsDom.Doc == null)
                        return o;
                    var (lw, lh) = p.Shell.Viewport.LogicalSize;
                    o["page"] = new JsonObject
                    {
                        ["width"] = DOM.innerWidth,
                        ["height"] = DOM.innerHeight,
                        ["viewport"] = $"{lw}x{lh}",
                        ["domFrame"] = DOM.Frame,
                        ["layouts"] = Dom.Layout.LayoutEngine.LayoutCount,
                    };
                    o["selected"] = p.Selected != null ? NodeJson(p.Selected) : null;
                    o["highlight"] = p.ApiHighlight != null ? NodeJson(p.ApiHighlight) : null;
                    o["edited"] = new JsonArray(p.Edits.Edited().Select(e => (JsonNode?)p.Edits.SelectorFor(e)).ToArray());
                    return o;
                }
            case "tree":
                {
                    var doc = Doc();
                    Element root = Q(q, "selector") is { Length: > 0 } sel ? ElementsDom.Query(doc, sel) ?? throw new ArgumentException($"no element matches '{sel}'") : doc.documentElement;
                    int depth = Math.Clamp(EditorApiRoutes.I(q, "depth") ?? 3, 0, 64);
                    int limit = Math.Clamp(EditorApiRoutes.I(q, "limit") ?? 400, 1, 20000);
                    int count = 0;
                    var tree = TreeJson(root, depth, limit, ref count);
                    return new JsonObject { ["count"] = count, ["truncated"] = count >= limit, ["root"] = tree };
                }
            case "select":
                {
                    var doc = Doc();
                    Element? el;
                    if (Q(q, "selector") is { Length: > 0 } sel)
                        el = ElementsDom.Query(doc, sel) ?? throw new ArgumentException($"no element matches '{sel}'");
                    else if (Num(q, "x") is double x && Num(q, "y") is double y)
                        el = EditorApiRoutes.B(q, "hit") ? doc.elementFromPoint(x, y) : ElementsDom.InspectHit(doc, (float)x, (float)y);
                    else
                        throw new ArgumentException("select needs selector= or x=&y= (page px)");
                    if (el == null)
                        throw new ArgumentException("no element there");
                    p.Select(el);
                    if (EditorApiRoutes.B(q, "focus"))
                        p.Focus();
                    if (Q(q, "tab") is { Length: > 0 } tab)
                        p.ShowTab(tab.ToLowerInvariant() switch
                        {
                            "computed" or "1" => 1,
                            "attributes" or "attrs" or "2" => 2,
                            _ => 0
                        });
                    return new JsonObject { ["element"] = NodeJson(el), ["selector"] = ElementsDom.SelectorOf(el) };
                }
            case "inspect":
                return Inspect(p, Target(p, q), q);
            case "style":
                {
                    var el = Target(p, q);
                    var name = Q(q, "name") ?? throw new ArgumentException("style needs name=");
                    var prop = ElementsDom.PropertyName(name) ?? throw new ArgumentException($"unknown CSS property '{name}'");
                    bool ok;
                    string? err;
                    if (Q(q, "enabled") is { } en)
                        ok = p.Edits.ToggleStyle(el, prop, en is "1" or "true", out err);
                    else if (EditorApiRoutes.B(q, "remove"))
                        ok = p.Edits.RemoveStyle(el, prop, out err);
                    else
                        ok = p.Edits.SetStyle(el, prop, Q(q, "value") ?? "", Q(q, "important") is { } imp ? imp is "1" or "true" : null, out err);
                    var o = new JsonObject
                    {
                        ["applied"] = ok,
                        ["name"] = prop,
                        ["inline"] = (el as HTMLElement)?.style.getPropertyValue(prop) ?? "",
                        ["computed"] = el._connected ? DOM.getComputedStyle(el).getPropertyValue(prop) : "",
                        ["disabled"] = p.Edits.DisabledOf(el).Any(d => d.Name == prop),
                    };
                    if (err != null)
                        o["error"] = err;
                    if (!ok)
                        o["ok"] = false;
                    return o;
                }
            case "attr":
                {
                    var el = Target(p, q);
                    var name = Q(q, "name") ?? throw new ArgumentException("attr needs name=");
                    bool ok;
                    string? err;
                    if (Q(q, "rename") is { Length: > 0 } to)
                        ok = p.Edits.RenameAttr(el, name, to, out err);
                    else if (EditorApiRoutes.B(q, "remove"))
                        ok = p.Edits.SetAttr(el, name, null, out err);
                    else
                        ok = p.Edits.SetAttr(el, name, Q(q, "value") ?? "", out err);
                    var o = new JsonObject { ["applied"] = ok, ["attributes"] = Attrs(el), ["element"] = NodeJson(el) };
                    if (err != null)
                        o["error"] = err;
                    if (!ok)
                        o["ok"] = false;
                    return o;
                }
            case "text":
                {
                    var el = Target(p, q);
                    bool ok = p.Edits.SetTextContent(el, Q(q, "value") ?? "", out var err);
                    var o = new JsonObject { ["applied"] = ok, ["text"] = el.textContent ?? "" };
                    if (err != null)
                        o["error"] = err;
                    if (!ok)
                        o["ok"] = false;
                    return o;
                }
            case "reset":
                {
                    var el = Target(p, q);
                    bool had = p.Edits.Tracked(el);
                    p.Edits.Reset(el);
                    return new JsonObject { ["reset"] = had, ["element"] = NodeJson(el) };
                }
            case "copy":
                {
                    string kind = (Q(q, "as") ?? "css").ToLowerInvariant();
                    if (kind is not ("css" or "ts"))
                        throw new ArgumentException("copy?as=css|ts");
                    IEnumerable<Element> els = EditorApiRoutes.B(q, "all") ? p.Edits.Edited().ToList() : new[] { Target(p, q) };
                    var text = string.Join("\n\n", els.Select(e => kind == "css" ? p.Edits.CopyCss(e) : p.Edits.CopyTs(e)));
                    if (EditorApiRoutes.B(q, "clip"))
                        p.Copy(text, kind == "css" ? "CSS" : "TypeScript");
                    return new JsonObject { ["as"] = kind, ["text"] = text };
                }
            case "changes":
                {
                    Doc();
                    var arr = new JsonArray();
                    foreach (var e in p.Edits.Edited())
                        arr.Add(new JsonObject { ["selector"] = p.Edits.SelectorFor(e), ["css"] = p.Edits.CopyCss(e), ["ts"] = p.Edits.CopyTs(e) });
                    return new JsonObject { ["count"] = arr.Count, ["elements"] = arr };
                }
            case "highlight":
                {
                    var doc = Doc();
                    if (EditorApiRoutes.B(q, "off") || (Q(q, "selector") is "" or null && Num(q, "x") == null && !EditorApiRoutes.B(q, "selected")))
                    {
                        p.ApiHighlight = null;
                        return new JsonObject { ["highlight"] = null };
                    }
                    Element? el;
                    if (EditorApiRoutes.B(q, "selected"))
                        el = p.Selected;
                    else if (Q(q, "selector") is { Length: > 0 } sel)
                        el = ElementsDom.Query(doc, sel) ?? throw new ArgumentException($"no element matches '{sel}'");
                    else
                        el = ElementsDom.InspectHit(doc, (float)(Num(q, "x") ?? 0), (float)(Num(q, "y") ?? 0));
                    p.ApiHighlight = el;
                    return new JsonObject { ["highlight"] = el != null ? NodeJson(el) : null, ["box"] = el != null ? BoxJson(el) : null };
                }
            case "pick":
                {
                    Doc();
                    if (Q(q, "on") is { } on)
                        p.SetPicking(on is "1" or "true");
                    return new JsonObject { ["pick"] = p.Picking };
                }
            case "hits":
                {
                    var doc = Doc();
                    var x = Num(q, "x") ?? throw new ArgumentException("hits needs x=&y= (page px)");
                    var y = Num(q, "y") ?? throw new ArgumentException("hits needs x=&y= (page px)");
                    var arr = new JsonArray();
                    foreach (var (e, paints, why) in ElementsDom.HitsAt(doc, (float)x, (float)y, Math.Clamp(EditorApiRoutes.I(q, "limit") ?? 40, 1, 500)))
                    {
                        var o = new JsonObject { ["label"] = ElementsDom.Label(e), ["selector"] = ElementsDom.SelectorOf(e), ["paints"] = paints };
                        if (why != null)
                            o["skipped"] = why;
                        arr.Add(o);
                    }
                    return new JsonObject
                    {
                        ["picked"] = ElementsDom.InspectHit(doc, (float)x, (float)y) is { } pk ? ElementsDom.SelectorOf(pk) : null,
                        ["hit"] = doc.elementFromPoint(x, y) is { } hp ? ElementsDom.SelectorOf(hp) : null,
                        ["boxes"] = arr
                    };
                }
            case "state":
                return p.StateJson(EditorApiRoutes.B(q, "reload"));
            case "search":
                {
                    var doc = Doc();
                    var qq = Q(q, "q") ?? Q(q, "query") ?? throw new ArgumentException("search needs q=");
                    int limit = Math.Clamp(EditorApiRoutes.I(q, "limit") ?? 50, 1, 5000);
                    var m = p.SearchFor(doc, qq);
                    return new JsonObject { ["count"] = m.Count, ["matches"] = new JsonArray(m.Take(limit).Select(e => (JsonNode?)NodeJson(e)).ToArray()) };
                }
            default:
                throw new ArgumentException($"unknown elements endpoint '{cmd}' — {Help}");
        }
    }

    private static double? Num(IDictionary<string, string> q, string k)
        => double.TryParse(Q(q, k), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : null;

    private static double R(double v) => Math.Round(v, 2);

    internal static JsonObject NodeJson(Element e)
    {
        var o = new JsonObject
        {
            ["tag"] = e._local,
            ["id"] = e._id,
            ["classes"] = new JsonArray(e._classes.Select(c => (JsonNode?)c).ToArray()),
            ["selector"] = e._connected ? ElementsDom.SelectorOf(e) : null,
            ["children"] = ElementsDom.ElementChildCount(e),
            ["rendered"] = ElementsDom.Rendered(e),
        };
        if (e._connected)
        {
            var r = e.getBoundingClientRect();
            o["rect"] = new JsonObject { ["x"] = R(r.x), ["y"] = R(r.y), ["w"] = R(r.width), ["h"] = R(r.height) };
        }
        if (ElementsDom.OwnText(e, 80) is { } t)
            o["text"] = t;
        return o;
    }

    private static JsonObject TreeJson(Element e, int depth, int limit, ref int count)
    {
        count++;
        var o = NodeJson(e);
        if (depth <= 0 || !ElementsDom.HasElementChild(e))
            return o;
        var kids = new JsonArray();
        for (var n = e._first; n != null; n = n._next)
        {
            if (n is not Element c)
                continue;
            if (count >= limit)
                break;
            kids.Add(TreeJson(c, depth - 1, limit, ref count));
        }
        o["kids"] = kids;
        return o;
    }

    private static JsonObject Attrs(Element e)
    {
        var o = new JsonObject();
        foreach (var n in e.getAttributeNames())
            o[n] = ElementsEdits.AttrValue(e, n);
        if (e is HTMLElement h && !o.ContainsKey("style") && (h._style?.length ?? 0) > 0)
            o["style"] = h.style.cssText;
        return o;
    }

    private static JsonObject? BoxJson(Element e)
    {
        if (ElementsDom.BoxOf(e) is not { } b)
            return null;
        JsonObject Edges(float t, float r, float bo, float l) => new()
        {
            ["top"] = R(t),
            ["right"] = R(r),
            ["bottom"] = R(bo),
            ["left"] = R(l)
        };
        return new JsonObject
        {
            ["rendered"] = b.Rendered,
            ["rect"] = new JsonObject { ["x"] = R(b.X), ["y"] = R(b.Y), ["w"] = R(b.W), ["h"] = R(b.H) },
            ["margin"] = Edges(b.MT, b.MR, b.MB, b.ML),
            ["border"] = Edges(b.BT, b.BR, b.BB, b.BL),
            ["padding"] = Edges(b.PT, b.PR, b.PB, b.PL),
            ["content"] = new JsonObject { ["w"] = R(b.ContentW), ["h"] = R(b.ContentH) },
        };
    }

    private static JsonObject Inspect(ElementsPanel p, Element el, IDictionary<string, string> q)
    {
        var o = new JsonObject
        {
            ["element"] = NodeJson(el),
            ["path"] = new JsonArray(ElementsDom.PathOf(el).Select(e => (JsonNode?)ElementsDom.Label(e)).ToArray()),
            ["attributes"] = Attrs(el),
        };
        var inline = new JsonObject();
        foreach (var (n, v, imp) in ElementsDom.InlineEntries(el))
            inline[n] = imp ? v + " !important" : v;
        o["inlineStyle"] = inline;
        var dis = new JsonObject();
        foreach (var d in p.Edits.DisabledOf(el))
            dis[d.Name] = d.Important ? d.Value + " !important" : d.Value;
        o["disabledStyle"] = dis;
        if (el._connected)
        {
            var props = Q(q, "props") is { Length: > 0 } ps
                ? ps.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(n => ElementsDom.PropertyName(n) ?? n).ToHashSet()
                : null;
            bool all = Q(q, "all") is not ("0" or "false");
            var comp = new JsonObject();
            foreach (var (n, v) in ElementsDom.Computed(el, all, props))
                comp[n] = v;
            o["computed"] = comp;
            o["box"] = BoxJson(el);
            if (EditorApiRoutes.B(q, "rules"))
                o["rules"] = new JsonArray(ElementsDom.MatchedRules(el).Select(r => (JsonNode?)new JsonObject
                {
                    ["selector"] = r.Selector,
                    ["userAgent"] = r.UserAgent,
                    ["inline"] = r.Inline,
                    ["decls"] = new JsonArray(r.Decls.Select(d => (JsonNode?)new JsonObject
                    {
                        ["name"] = d.Name,
                        ["value"] = d.Value,
                        ["important"] = d.Important,
                        ["overridden"] = d.Overridden
                    }).ToArray()),
                }).ToArray());
        }
        o["text"] = el.textContent is { } t ? (t.Length > 2000 ? t[..2000] + "…" : t) : "";
        o["canEditText"] = ElementsDom.CanEditText(el);
        o["edited"] = p.Edits.IsEdited(el);
        return o;
    }
}

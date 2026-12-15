using System.Globalization;

namespace BdvEngine.Dom.Css;

/// <summary>[dom-layout] An <c>@container [name] &lt;condition&gt;</c> rule condition (nested ones chain through Outer).</summary>
internal sealed class ContainerCond
{
    public string? Name;
    public string Query = "";
    public ContainerCond? Outer;
}

/// <summary>
/// [dom-layout] CSS container queries (size queries) the way Chrome evaluates them: a rule inside <c>@container</c> applies
/// when the element's nearest ancestor size container (<c>container-type: inline-size | size</c>, with the name when one is
/// given; a pseudo-element's own element counts) satisfies the condition — width / height / inline-size / block-size /
/// aspect-ratio / orientation features, range syntax, and / or / not — against its content box as laid out. Sizes come from
/// the last layout: after it, a container whose size differs from the one its descendants were matched with restyles its
/// subtree and the document lays out again (<see cref="Layout.LayoutEngine"/>.Flush), so a frame ends consistent.
/// </summary>
internal static class ContainerQuery
{
    /// <summary>Containers some rule was evaluated against, with the content size used (NaN: no layout yet).</summary>
    private static readonly Dictionary<Element, (float w, float h)> _evaluated = new();
    internal static bool Any => _evaluated.Count > 0;

    internal static ContainerCond Parse(string prelude, ContainerCond? outer)
    {
        var p = prelude.Trim();
        string? name = null;
        // an optional container name before the condition
        if (p.Length > 0 && !p.StartsWith("(") && !p.StartsWith("not ", StringComparison.OrdinalIgnoreCase))
        {
            int sp = 0;
            while (sp < p.Length && !char.IsWhiteSpace(p[sp]) && p[sp] != '(')
                sp++;
            name = p[..sp];
            p = p[sp..].Trim();
        }
        return new ContainerCond { Name = name, Query = p, Outer = outer };
    }

    private static Element? ContainerFor(Element e, string? name, bool self)
    {
        for (var n = self ? e : e._parent as Element; n != null; n = n._parent as Element)
        {
            var cs = n._st?.Style;
            if (cs == null || cs.ContainerType == 0)
                continue;
            if (name != null && (cs.ContainerNames == null || Array.IndexOf(cs.ContainerNames, name) < 0))
                continue;
            return n;
        }
        return null;
    }

    internal static bool Matches(Element e, ContainerCond c, bool pseudo)
    {
        for (var x = c; x != null; x = x.Outer)
        {
            var ct = ContainerFor(e, x.Name, pseudo);
            if (ct == null)
                return false;
            var (w, h) = SizeOf(ct);
            _evaluated[ct] = (w, h);
            if (float.IsNaN(w))
                return false;
            var cs = ct._st!.Style!;
            if (!EvalList(x.Query, w, cs.ContainerType == 2 ? h : float.NaN, cs.FontSize))
                return false;
        }
        return true;
    }

    /// <summary>The content-box size of a container as last laid out (NaN when it has no box yet).</summary>
    private static (float w, float h) SizeOf(Element ct)
    {
        var b = ct._box;
        if (b == null || !b.Rendered || b.LastW == 0 && b.LastH == 0 && !b.HasLastConstraint)
            return (float.NaN, float.NaN);
        return (b.ContentW, b.ContentH);
    }

    /// <summary>After a layout: containers whose size changed since their descendants were matched restyle them (true when
    /// a style + layout pass must follow).</summary>
    internal static bool Revalidate()
    {
        if (_evaluated.Count == 0)
            return false;
        bool any = false;
        List<Element>? drop = null;
        foreach (var (el, (w, h)) in _evaluated)
        {
            if (!el._connected)
            {
                (drop ??= new()).Add(el);
                continue;
            }
            var (nw, nh) = SizeOf(el);
            bool same = (float.IsNaN(w) && float.IsNaN(nw) || Math.Abs(w - nw) < 0.001f) && (float.IsNaN(h) && float.IsNaN(nh) || Math.Abs(h - nh) < 0.001f);
            if (same)
                continue;
            StyleEngine.Mark(el, rematch: true, subtree: true);
            (drop ??= new()).Add(el);   // its descendants register it again when they are matched
            any = true;
        }
        if (drop != null)
        foreach (var el in drop)
            _evaluated.Remove(el);
        return any;
    }

    // ── condition evaluation (width / height against the container's content box) ──

    private static bool EvalList(string q, float w, float h, float em)
    {
        q = q.Trim();
        if (q.Length == 0)
            return true;
        // or / and at the top level
        var ors = Split(q, " or ");
        if (ors.Count > 1)
            return ors.Any(p => EvalList(p, w, h, em));
        var ands = Split(q, " and ");
        if (ands.Count > 1)
            return ands.All(p => EvalList(p, w, h, em));
        if (q.StartsWith("not ", StringComparison.OrdinalIgnoreCase))
            return !EvalList(q[4..], w, h, em);
        if (q.StartsWith("(") && q.EndsWith(")") && Closes(q))
            return Feature(q[1..^1].Trim(), w, h, em);
        return false;
    }

    private static bool Closes(string q)
    {
        int d = 0;
        for (int i = 0; i < q.Length; i++)
        {
            if (q[i] == '(')
                d++;
            else if (q[i] == ')')
            {
                d--;
                if (d == 0 && i != q.Length - 1)
                    return false;
            }
        }
        return true;
    }

    private static List<string> Split(string q, string sep)
    {
        var r = new List<string>();
        int d = 0, st = 0;
        for (int i = 0; i < q.Length; i++)
        {
            if (q[i] == '(')
                d++;
            else if (q[i] == ')')
                d--;
            else if (d == 0 && i + sep.Length <= q.Length && string.Compare(q, i, sep, 0, sep.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                r.Add(q[st..i]);
                st = i + sep.Length;
                i += sep.Length - 1;
            }
        }
        r.Add(q[st..]);
        return r;
    }

    private static bool Feature(string f, float w, float h, float em)
    {
        if (f.StartsWith("(") || f.StartsWith("not ", StringComparison.OrdinalIgnoreCase) || f.Contains(" and ", StringComparison.OrdinalIgnoreCase) || f.Contains(" or ", StringComparison.OrdinalIgnoreCase))
            return EvalList(f, w, h, em);
        float Val(string name) => name.Trim().ToLowerInvariant() switch
        {
            "width" or "inline-size" => w,
            "height" or "block-size" => h,
            "aspect-ratio" => w / h,
            _ => float.NaN,
        };
        // range syntax: (width > 600px), (400px <= width < 700px)
        var ops = new[] { ">=", "<=", ">", "<", "=" };
        if (!f.Contains(':') && f.IndexOfAny(new[] { '<', '>', '=' }) > 0)
        {
            var parts = new List<string>();
            var opsSeen = new List<string>();
            int i = 0, st = 0;
            while (i < f.Length)
            {
                string? op = ops.FirstOrDefault(o => string.CompareOrdinal(f, i, o, 0, o.Length) == 0);
                if (op != null)
                {
                    parts.Add(f[st..i].Trim());
                    opsSeen.Add(op);
                    i += op.Length;
                    st = i;
                }
                else
                    i++;
            }
            parts.Add(f[st..].Trim());
            bool ok = true;
            for (int k = 0; k < opsSeen.Count; k++)
            {
                float a = Len(parts[k], em) ?? Val(parts[k]), b = Len(parts[k + 1], em) ?? Val(parts[k + 1]);
                if (float.IsNaN(a) || float.IsNaN(b))
                    return false;
                ok &= opsSeen[k] switch
                {
                    ">=" => a >= b,
                    "<=" => a <= b,
                    ">" => a > b,
                    "<" => a < b,
                    _ => Math.Abs(a - b) < 0.001f
                };
            }
            return ok;
        }
        int colon = f.IndexOf(':');
        string feat = (colon < 0 ? f : f[..colon]).Trim().ToLowerInvariant();
        string value = colon < 0 ? "" : f[(colon + 1)..].Trim();
        float x = Len(value, em) ?? float.NaN;
        switch (feat)
        {
            case "min-width":
            case "min-inline-size":
                return !float.IsNaN(w) && w >= x;
            case "max-width":
            case "max-inline-size":
                return !float.IsNaN(w) && w <= x;
            case "width":
            case "inline-size":
                return colon < 0 ? !float.IsNaN(w) && w > 0 : Math.Abs(w - x) < 0.001f;
            case "min-height":
            case "min-block-size":
                return !float.IsNaN(h) && h >= x;
            case "max-height":
            case "max-block-size":
                return !float.IsNaN(h) && h <= x;
            case "height":
            case "block-size":
                return colon < 0 ? !float.IsNaN(h) && h > 0 : !float.IsNaN(h) && Math.Abs(h - x) < 0.001f;
            case "orientation":
                return !float.IsNaN(h) && value.ToLowerInvariant() == (w > h ? "landscape" : "portrait");
            case "aspect-ratio":
            case "min-aspect-ratio":
            case "max-aspect-ratio":
                {
                    if (float.IsNaN(h) || h == 0)
                        return false;
                    var pr = value.Split('/');
                    float r = pr.Length == 2 && float.TryParse(pr[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var ra) && float.TryParse(pr[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var rb) && rb != 0 ? ra / rb
                        : float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var r1) ? r1 : float.NaN;
                    return feat == "aspect-ratio" ? Math.Abs(w / h - r) < 1e-3 : feat == "min-aspect-ratio" ? w / h >= r : w / h <= r;
                }
        }
        return false;
    }

    private static float? Len(string v, float em)
    {
        v = v.Trim().ToLowerInvariant();
        float mul = 1;
        if (v.EndsWith("px"))
            v = v[..^2];
        else if (v.EndsWith("rem"))
        {
            v = v[..^3];
            mul = DOM.document.documentElement?._st?.Style?.FontSize ?? 16;
        }
        else if (v.EndsWith("em"))
        {
            v = v[..^2];
            mul = em;
        }
        else if (v.EndsWith("vw"))
        {
            v = v[..^2];
            mul = DOM.ViewportWidth / 100f;
        }
        else if (v.EndsWith("vh"))
        {
            v = v[..^2];
            mul = DOM.ViewportHeight / 100f;
        }
        else if (v.Length > 0 && !char.IsDigit(v[^1]) && v[^1] != '.')
            return null;
        return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f * mul : null;
    }
}

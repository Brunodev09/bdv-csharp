using System.Globalization;

namespace BdvEngine.Dom.Css;

/// <summary>@media / matchMedia evaluation against the viewport (screen, width/height ranges, orientation,
/// prefers-*: light, no reduced motion; hover / fine pointer).</summary>
public static class MediaQuery
{
    private static readonly Dictionary<string, bool> _cache = new();
    private static float _cw = -1, _ch = -1;

    public static bool Evaluate(string query)
    {
        float w = DOM.ViewportWidth, h = DOM.ViewportHeight;
        if (w != _cw || h != _ch)
        {
            _cache.Clear();
            _cw = w;
            _ch = h;
        }
        if (_cache.TryGetValue(query, out var r))
            return r;
        r = EvalList(query, w, h);
        _cache[query] = r;
        return r;
    }

    private static bool EvalList(string q, float w, float h)
    {
        // comma = or
        foreach (var part in SplitTop(q, ','))
            if (EvalOne(part.Trim(), w, h))
                return true;
        return false;
    }

    private static bool EvalOne(string q, float w, float h)
    {
        if (q.Length == 0)
            return true;
        bool not = false;
        if (q.StartsWith("not ", StringComparison.OrdinalIgnoreCase))
        {
            not = true;
            q = q[4..].Trim();
        }
        if (q.StartsWith("only ", StringComparison.OrdinalIgnoreCase))
            q = q[5..].Trim();
        bool result = true;
        foreach (var raw in SplitAnd(q))
        {
            var c = raw.Trim();
            if (c.Length == 0)
                continue;
            bool v;
            if (c.StartsWith("("))
            {
                var inner = c.Trim('(', ')').Trim();
                if (inner.Contains(" or ", StringComparison.OrdinalIgnoreCase) || inner.Contains(" and ", StringComparison.OrdinalIgnoreCase) || inner.StartsWith("not ", StringComparison.OrdinalIgnoreCase))
                    v = inner.Contains(" or ", StringComparison.OrdinalIgnoreCase) ? inner.Split(" or ", StringSplitOptions.RemoveEmptyEntries).Any(p => EvalOne(p.Trim(), w, h)) : EvalOne(inner, w, h);
                else
                    v = Feature(inner, w, h);
            }
            else
                v = c.ToLowerInvariant() is "all" or "screen";
            result &= v;
        }
        return not ? !result : result;
    }

    private static IEnumerable<string> SplitAnd(string q)
    {
        int depth = 0, st = 0;
        for (int i = 0; i < q.Length; i++)
        {
            if (q[i] == '(')
                depth++;
            else if (q[i] == ')')
                depth--;
            else if (depth == 0 && i + 5 <= q.Length && q.Substring(i, 5).Equals(" and ", StringComparison.OrdinalIgnoreCase))
            {
                yield return q[st..i];
                st = i + 5;
                i += 4;
            }
        }
        yield return q[st..];
    }

    private static IEnumerable<string> SplitTop(string q, char sep)
    {
        int depth = 0, st = 0;
        for (int i = 0; i < q.Length; i++)
        {
            if (q[i] == '(')
                depth++;
            else if (q[i] == ')')
                depth--;
            else if (depth == 0 && q[i] == sep)
            {
                yield return q[st..i];
                st = i + 1;
            }
        }
        yield return q[st..];
    }

    private static bool Feature(string f, float w, float h)
    {
        // range syntax: (width >= 600px), (400px <= width <= 700px)
        foreach (var op in new[] { ">=", "<=", ">", "<", "=" })
        {
            int i = f.IndexOf(op, StringComparison.Ordinal);
            if (i <= 0 || f.Contains(':'))
                continue;
            var parts = f.Split(new[] { ">=", "<=", ">", "<", "=" }, StringSplitOptions.None).Select(p => p.Trim()).ToArray();
            if (parts.Length == 2)
            {
                string name = parts[0], val = parts[1];
                bool flip = false;
                if (Px(name) != null)
                {
                    (name, val) = (val, name);
                    flip = true;
                }
                float v = name.ToLowerInvariant() == "height" ? h : w;
                float x = Px(val) ?? 0;
                string o = op;
                if (flip)
                    o = o switch
                    {
                        ">=" => "<=",
                        "<=" => ">=",
                        ">" => "<",
                        "<" => ">",
                        _ => o
                    };
                return o switch
                {
                    ">=" => v >= x,
                    "<=" => v <= x,
                    ">" => v > x,
                    "<" => v < x,
                    _ => v == x
                };
            }
            return true;
        }
        int colon = f.IndexOf(':');
        string feat = (colon < 0 ? f : f[..colon]).Trim().ToLowerInvariant();
        string value = colon < 0 ? "" : f[(colon + 1)..].Trim().ToLowerInvariant();
        switch (feat)
        {
            case "min-width":
                return w >= (Px(value) ?? 0);
            case "max-width":
                return w <= (Px(value) ?? float.MaxValue);
            case "width":
                return colon < 0 || Math.Abs(w - (Px(value) ?? -1)) < 0.5f;
            case "min-height":
                return h >= (Px(value) ?? 0);
            case "max-height":
                return h <= (Px(value) ?? float.MaxValue);
            case "height":
                return colon < 0 || Math.Abs(h - (Px(value) ?? -1)) < 0.5f;
            case "orientation":
                return value == (w >= h ? "landscape" : "portrait");
            case "min-aspect-ratio":
                return w / h >= Ratio(value);
            case "max-aspect-ratio":
                return w / h <= Ratio(value);
            case "aspect-ratio":
                return Math.Abs(w / h - Ratio(value)) < 1e-3;
            case "prefers-reduced-motion":
                return colon < 0 ? false : value == "no-preference";
            case "prefers-color-scheme":
                return value == "light";
            case "prefers-contrast":
                return value == "no-preference";
            case "hover":
            case "any-hover":
                return colon < 0 || value == "hover";
            case "pointer":
            case "any-pointer":
                return colon < 0 || value == "fine";
            case "min-resolution":
                return DOM.DevicePixelRatio >= Res(value);
            case "max-resolution":
                return DOM.DevicePixelRatio <= Res(value);
            case "-webkit-min-device-pixel-ratio":
                return DOM.DevicePixelRatio >= (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : 1);
            case "-webkit-max-device-pixel-ratio":
                return DOM.DevicePixelRatio <= (float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var r2) ? r2 : 1);
            case "color":
                return true;
            case "monochrome":
                return false;
            case "display-mode":
                return value == "browser";
            case "scripting":
                return value == "enabled";
        }
        return false;
    }

    private static float? Px(string v)
    {
        v = v.Trim().ToLowerInvariant();
        float mul = 1;
        if (v.EndsWith("px"))
            v = v[..^2];
        else if (v.EndsWith("rem"))
        {
            v = v[..^3];
            mul = 16;
        }
        else if (v.EndsWith("em"))
        {
            v = v[..^2];
            mul = 16;
        }
        return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ? f * mul : null;
    }

    private static float Ratio(string v)
    {
        var p = v.Split('/');
        if (p.Length == 2 && float.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) && float.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) && b != 0)
            return a / b;
        return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var r) ? r : 1;
    }

    private static float Res(string v)
    {
        v = v.Trim();
        if (v.EndsWith("dppx"))
            return float.Parse(v[..^4], CultureInfo.InvariantCulture);
        if (v.EndsWith("x"))
            return float.Parse(v[..^1], CultureInfo.InvariantCulture);
        if (v.EndsWith("dpi"))
            return float.Parse(v[..^3], CultureInfo.InvariantCulture) / 96f;
        return 1;
    }
}

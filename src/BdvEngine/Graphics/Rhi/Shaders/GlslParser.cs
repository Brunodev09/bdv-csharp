namespace BdvEngine.Rhi.Shaders;

internal enum GlslItemKind
{
    Directive, GlslDecl, Function, Empty
}

internal sealed class GlslDeclarator
{
    public string Name = "";
    public int NameTok = -1;
    /// <summary>Token ranges [s, e) inside each <c>[ ]</c> (empty range = unsized).</summary>
    public List<(int S, int E)> Dims = new();
    public int InitStart = -1, InitEnd = -1;
}

/// <summary>A declaration statement (global, struct member or block member).</summary>
internal sealed class GlslDecl
{
    public int Start, End;
    public List<string> Quals = new();
    public List<(string Key, string? Value)> Layout = new();
    public string? Precision;
    public string? TypeName;
    public List<(int S, int E)> TypeDims = new();
    public bool IsStructDef, IsBlock, IsPrecisionStmt, IsQualifierOnly;
    public string? StructName, BlockName;
    public int BodyStart = -1, BodyEnd = -1;   // tokens strictly inside { }
    public List<GlslDeclarator> Vars = new();
    public bool Has(string q) => Quals.Contains(q);
    public int? LayoutInt(string key)
    {
        foreach (var (k, v) in Layout)
        if (k == key && v != null && int.TryParse(v, out var n))
            return n;
        return null;
    }
}

internal sealed class GlslParam
{
    public int Start, End;
    public List<string> Quals = new();
    public string Type = "";
    public string? Name;
    public int NameTok = -1;
    public bool HasDims;
}

internal sealed class GlslFuncDef
{
    public string Name = "";
    public int NameTok, HeaderStart, ParenOpen, ParenClose;
    public int BodyOpen = -1, BodyClose = -1;   // -1 = prototype
    public List<GlslParam> Params = new();
    public bool IsPrototype => BodyOpen < 0;
}

internal sealed class GlslItem
{
    public GlslItemKind Kind;
    public int Start, End;
    public GlslDecl? D;
    public GlslFuncDef? F;
}

/// <summary>[webgpu] Top-level structure of a preprocessed GLSL stage: directives, declarations (with qualifiers,
/// types, declarators, struct/block bodies) and function definitions/prototypes. Expressions are not parsed — the
/// translator rewrites them token by token.</summary>
internal static class GlslParser
{
    public static int Match(List<GlslTok> t, int open)
    {
        string o = t[open].Text, c = o == "(" ? ")" : o == "[" ? "]" : "}";
        int depth = 0;
        for (int i = open; i < t.Count; i++)
        {
            if (t[i].Kind == GlslTokKind.Punct)
            {
                if (t[i].Text == o)
                    depth++;
                else if (t[i].Text == c && --depth == 0)
                    return i;
            }
            if (t[i].Kind == GlslTokKind.End)
                return i;
        }
        return t.Count - 1;
    }

    public static List<GlslItem> Parse(List<GlslTok> t, List<string> errors)
    {
        var items = new List<GlslItem>();
        int i = 0;
        while (t[i].Kind != GlslTokKind.End)
        {
            if (t[i].Kind == GlslTokKind.Directive)
            {
                items.Add(new GlslItem { Kind = GlslItemKind.Directive, Start = i, End = i + 1 });
                i++;
                continue;
            }
            if (t[i].Is(";"))
            {
                items.Add(new GlslItem { Kind = GlslItemKind.Empty, Start = i, End = i + 1 });
                i++;
                continue;
            }
            int s = i, j = i, end;
            bool func = false;
            while (true)
            {
                var x = t[j];
                if (x.Kind == GlslTokKind.End)
                {
                    errors.Add($"line {t[s].Line}: unterminated declaration");
                    end = j;
                    break;
                }
                if (x.Kind == GlslTokKind.Punct && (x.Text == "(" || x.Text == "["))
                {
                    j = Match(t, j) + 1;
                    continue;
                }
                if (x.Is("{"))
                {
                    if (j > s && t[j - 1].Is(")"))
                    {
                        end = Match(t, j) + 1;
                        func = true;
                        break;
                    }
                    j = Match(t, j) + 1;
                    continue;
                }
                if (x.Is(";"))
                {
                    end = j + 1;
                    break;
                }
                j++;
            }
            var item = new GlslItem { Start = s, End = end };
            if (func)
            {
                item.Kind = GlslItemKind.Function;
                item.F = ParseFunc(t, s, end, errors);
            }
            else
            {
                var proto = FindPrototypeParen(t, s, end);
                if (proto >= 0)
                {
                    item.Kind = GlslItemKind.Function;
                    item.F = ParseFunc(t, s, end, errors);
                }
                else
                {
                    item.Kind = GlslItemKind.GlslDecl;
                    item.D = ParseDecl(t, s, end, errors);
                }
            }
            items.Add(item);
            i = end;
        }
        return items;
    }

    /// <summary>A ';'-terminated statement is a prototype when its first top-level '(' (not layout's) follows an
    /// identifier and comes before any '=' or '{'.</summary>
    private static int FindPrototypeParen(List<GlslTok> t, int s, int e)
    {
        for (int i = s; i < e; i++)
        {
            if (t[i].Is("=") || t[i].Is("{"))
                return -1;
            if (t[i].Is("("))
            {
                if (i > s && t[i - 1].Is("layout"))
                {
                    i = Match(t, i);
                    continue;
                }
                return i > s && t[i - 1].Kind == GlslTokKind.Ident ? i : -1;
            }
            if (t[i].Is("["))
                i = Match(t, i);
        }
        return -1;
    }

    private static GlslFuncDef ParseFunc(List<GlslTok> t, int s, int e, List<string> errors)
    {
        var f = new GlslFuncDef { HeaderStart = s };
        int i = s;
        for (; i < e; i++)
        {
            if (t[i].Is("(") && i > s && t[i - 1].Is("layout"))
            {
                i = Match(t, i);
                continue;
            }
            if (t[i].Is("("))
                break;
        }
        f.ParenOpen = i;
        f.ParenClose = Match(t, i);
        f.NameTok = i - 1;
        f.Name = t[i - 1].Text;
        if (f.ParenClose + 1 < e && t[f.ParenClose + 1].Is("{"))
        {
            f.BodyOpen = f.ParenClose + 1;
            f.BodyClose = Match(t, f.BodyOpen);
        }
        // params
        int ps = f.ParenOpen + 1;
        int depth = 0;
        var ranges = new List<(int, int)>();
        for (int k = ps; k < f.ParenClose; k++)
        {
            var x = t[k];
            if (x.Is("(") || x.Is("["))
                depth++;
            else if (x.Is(")") || x.Is("]"))
                depth--;
            else if (x.Is(",") && depth == 0)
            {
                ranges.Add((ps, k));
                ps = k + 1;
            }
        }
        if (ps < f.ParenClose)
            ranges.Add((ps, f.ParenClose));
        foreach (var (a, b) in ranges)
        {
            if (b - a == 1 && t[a].Is("void"))
                continue;
            var p = new GlslParam { Start = a, End = b };
            int k = a;
            while (k < b && (GlslTypes.Qualifiers.Contains(t[k].Text) || GlslTypes.Precisions.Contains(t[k].Text)))
            {
                p.Quals.Add(t[k].Text);
                k++;
            }
            if (k < b)
            {
                p.Type = t[k].Text;
                k++;
            }
            while (k < b && t[k].Is("["))
            {
                p.HasDims = true;
                k = Match(t, k) + 1;
            }
            if (k < b && t[k].Kind == GlslTokKind.Ident)
            {
                p.Name = t[k].Text;
                p.NameTok = k;
                k++;
            }
            while (k < b && t[k].Is("["))
            {
                p.HasDims = true;
                k = Match(t, k) + 1;
            }
            f.Params.Add(p);
        }
        return f;
    }

    public static GlslDecl ParseDecl(List<GlslTok> t, int s, int e, List<string> errors)
    {
        var d = new GlslDecl { Start = s, End = e };
        int i = s;
        while (i < e)
        {
            var x = t[i];
            if (x.Is("layout") && t[i + 1].Is("("))
            {
                int close = Match(t, i + 1);
                int a = i + 2;
                for (int k = i + 2; k <= close; k++)
                {
                    if (k == close || (t[k].Is(",")))
                    {
                        if (k > a)
                        {
                            string key = t[a].Text;
                            string? val = null;
                            if (k - a >= 3 && t[a + 1].Is("="))
                                val = string.Concat(t.Skip(a + 2).Take(k - a - 2).Select(z => z.Text));
                            d.Layout.Add((key, val));
                        }
                        a = k + 1;
                    }
                    else if (t[k].Is("("))
                        k = Match(t, k);
                }
                i = close + 1;
                continue;
            }
            if (x.Kind == GlslTokKind.Ident && GlslTypes.Qualifiers.Contains(x.Text))
            {
                d.Quals.Add(x.Text);
                i++;
                continue;
            }
            if (x.Kind == GlslTokKind.Ident && GlslTypes.Precisions.Contains(x.Text))
            {
                d.Precision = x.Text;
                i++;
                continue;
            }
            break;
        }
        if (i >= e)
            return d;
        if (t[i].Is("precision"))
        {
            d.IsPrecisionStmt = true;
            return d;
        }
        if (t[i].Is(";"))
        {
            d.IsQualifierOnly = true;
            return d;
        }
        if (t[i].Is("struct"))
        {
            d.IsStructDef = true;
            i++;
            if (t[i].Kind == GlslTokKind.Ident)
            {
                d.StructName = t[i].Text;
                i++;
            }
            if (!t[i].Is("{"))
            {
                errors.Add($"line {t[i].Line}: expected '{{' after struct");
                return d;
            }
            d.BodyStart = i + 1;
            d.BodyEnd = Match(t, i);
            i = d.BodyEnd + 1;
            d.TypeName = d.StructName;
        }
        else if (t[i].Kind == GlslTokKind.Ident && t[i + 1].Is("{"))
        {
            d.IsBlock = true;
            d.BlockName = t[i].Text;
            d.BodyStart = i + 2;
            d.BodyEnd = Match(t, i + 1);
            i = d.BodyEnd + 1;
        }
        else if (t[i].Kind == GlslTokKind.Ident)
        {
            d.TypeName = t[i].Text;
            i++;
            while (i < e && t[i].Is("["))
            {
                int c = Match(t, i);
                d.TypeDims.Add((i + 1, c));
                i = c + 1;
            }
        }
        while (i < e && !t[i].Is(";"))
        {
            if (t[i].Is(","))
            {
                i++;
                continue;
            }
            if (t[i].Kind != GlslTokKind.Ident)
            {
                errors.Add($"line {t[i].Line}: unexpected '{t[i].Text}' in declaration");
                break;
            }
            var v = new GlslDeclarator { Name = t[i].Text, NameTok = i };
            i++;
            while (i < e && t[i].Is("["))
            {
                int c = Match(t, i);
                v.Dims.Add((i + 1, c));
                i = c + 1;
            }
            if (i < e && t[i].Is("="))
            {
                v.InitStart = i + 1;
                int k = i + 1;
                while (k < e && !t[k].Is(",") && !t[k].Is(";"))
                {
                    if (t[k].Is("(") || t[k].Is("[") || t[k].Is("{"))
                        k = Match(t, k);
                    k++;
                }
                v.InitEnd = k;
                i = k;
            }
            d.Vars.Add(v);
        }
        if (!d.IsStructDef && !d.IsBlock && d.Vars.Count == 0 && d.TypeName != null)
            d.IsQualifierOnly = true; // "invariant gl_Position;"
        return d;
    }

    /// <summary>Member declarations of a struct / block body.</summary>
    public static List<GlslDecl> ParseMembers(List<GlslTok> t, int s, int e, List<string> errors)
    {
        var res = new List<GlslDecl>();
        int i = s;
        while (i < e)
        {
            int j = i;
            while (j < e && !t[j].Is(";"))
            {
                if (t[j].Is("(") || t[j].Is("[") || t[j].Is("{"))
                    j = Match(t, j);
                j++;
            }
            if (j > i)
                res.Add(ParseDecl(t, i, Math.Min(j + 1, e), errors));
            i = j + 1;
        }
        return res;
    }
}

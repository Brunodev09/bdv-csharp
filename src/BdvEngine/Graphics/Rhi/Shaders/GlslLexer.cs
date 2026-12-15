using System.Text;

namespace BdvEngine.Rhi.Shaders;

internal enum GlslTokKind
{
    Ident, Number, Punct, Directive, End
}

/// <summary>One GLSL token. <see cref="Pre"/> is the whitespace (comments folded to a space) before it, so a token
/// stream re-emits the source with its layout intact.</summary>
internal sealed class GlslTok
{
    public GlslTokKind Kind;
    public string Text = "";
    public string Pre = "";
    public int Line;
    public override string ToString() => Text;
    public bool Is(string s) => Text == s && Kind != GlslTokKind.Directive;
}

/// <summary>[webgpu] A small but real GLSL tokenizer: comments, preprocessor lines (one token per logical line),
/// identifiers, numeric literals (int/uint/float/hex, exponents, suffixes) and multi-character operators.</summary>
internal static class GlslLexer
{
    private static readonly string[] Ops3 = { "<<=", ">>=" };
    private static readonly string[] Ops2 = { "++", "--", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "==", "!=", "<=", ">=", "&&", "||", "^^", "<<", ">>" };

    public static List<GlslTok> Lex(string src)
    {
        var toks = new List<GlslTok>();
        var pre = new StringBuilder();
        int i = 0, n = src.Length, line = 1;
        bool lineStart = true;
        while (i < n)
        {
            char c = src[i];
            if (c == '\n')
            {
                pre.Append(c);
                i++;
                line++;
                lineStart = true;
                continue;
            }
            if (c == ' ' || c == '\t' || c == '\r' || c == '\f' || c == '\v')
            {
                pre.Append(c);
                i++;
                continue;
            }
            if (c == '\\' && i + 1 < n && (src[i + 1] == '\n' || src[i + 1] == '\r'))
            {
                i++;
                continue;
            } // line continuation
            if (c == '/' && i + 1 < n && src[i + 1] == '/')
            {
                while (i < n && src[i] != '\n')
                    i++;
                pre.Append(' ');
                continue;
            }
            if (c == '/' && i + 1 < n && src[i + 1] == '*')
            {
                int e = src.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (e < 0)
                    e = n - 2;
                for (int k = i; k < e + 2 && k < n; k++)
                if (src[k] == '\n')
                {
                    pre.Append('\n');
                    line++;
                }
                pre.Append(' ');
                i = e + 2;
                continue;
            }
            var t = new GlslTok { Pre = pre.ToString(), Line = line };
            pre.Clear();
            if (c == '#' && lineStart)
            {
                int s = i;
                var sb = new StringBuilder();
                while (i < n && src[i] != '\n')
                {
                    if (src[i] == '\\' && i + 1 < n && src[i + 1] == '\n')
                    {
                        i += 2;
                        line++;
                        continue;
                    }
                    if (src[i] == '/' && i + 1 < n && src[i + 1] == '/')
                    {
                        while (i < n && src[i] != '\n')
                            i++;
                        break;
                    }
                    sb.Append(src[i]);
                    i++;
                }
                t.Kind = GlslTokKind.Directive;
                t.Text = sb.ToString().TrimEnd();
                toks.Add(t);
                continue;
            }
            lineStart = false;
            if (char.IsLetter(c) || c == '_')
            {
                int s = i;
                while (i < n && (char.IsLetterOrDigit(src[i]) || src[i] == '_'))
                    i++;
                t.Kind = GlslTokKind.Ident;
                t.Text = src.Substring(s, i - s);
            }
            else if (char.IsDigit(c) || (c == '.' && i + 1 < n && char.IsDigit(src[i + 1])))
            {
                int s = i;
                if (c == '0' && i + 1 < n && (src[i + 1] == 'x' || src[i + 1] == 'X'))
                {
                    i += 2;
                    while (i < n && Uri.IsHexDigit(src[i]))
                        i++;
                }
                else
                {
                    while (i < n && char.IsDigit(src[i]))
                        i++;
                    if (i < n && src[i] == '.')
                    {
                        i++;
                        while (i < n && char.IsDigit(src[i]))
                            i++;
                    }
                    if (i < n && (src[i] == 'e' || src[i] == 'E'))
                    {
                        int k = i + 1;
                        if (k < n && (src[k] == '+' || src[k] == '-'))
                            k++;
                        if (k < n && char.IsDigit(src[k]))
                        {
                            i = k;
                            while (i < n && char.IsDigit(src[i]))
                                i++;
                        }
                    }
                }
                while (i < n && (src[i] == 'u' || src[i] == 'U' || src[i] == 'f' || src[i] == 'F' || src[i] == 'l' || src[i] == 'L'))
                    i++;
                t.Kind = GlslTokKind.Number;
                t.Text = src.Substring(s, i - s);
            }
            else
            {
                t.Kind = GlslTokKind.Punct;
                string? op = null;
                foreach (var o in Ops3)
                if (string.CompareOrdinal(src, i, o, 0, 3) == 0)
                {
                    op = o;
                    break;
                }
                if (op == null)
                foreach (var o in Ops2)
                if (string.CompareOrdinal(src, i, o, 0, 2) == 0)
                {
                    op = o;
                    break;
                }
                op ??= c.ToString();
                t.Text = op;
                i += op.Length;
            }
            toks.Add(t);
        }
        toks.Add(new GlslTok { Kind = GlslTokKind.End, Pre = pre.ToString(), Line = line });
        return toks;
    }
}

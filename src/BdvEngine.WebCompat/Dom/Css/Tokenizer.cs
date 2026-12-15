using System.Globalization;
using System.Text;

namespace BdvEngine.Dom.Css;

internal enum Tk : byte
{
    Ident, Function, AtKeyword, Hash, String, Url, BadUrl, Number, Percentage, Dimension,
    Whitespace, Colon, Semicolon, Comma, LBracket, RBracket, LParen, RParen, LBrace, RBrace, Delim, EOF,
}

/// <summary>One CSS token. <see cref="Text"/>: ident / function name (without "(") / at-keyword (without "@") /
/// hash (without "#") / string contents / url / dimension unit / delimiter char.</summary>
internal readonly struct Token
{
    public readonly Tk Type;
    public readonly string Text;
    public readonly double Num;
    public readonly bool IsInteger;   // number tokens: written without '.' / exponent
    public readonly bool IdHash;      // hash tokens: valid identifier (#id)
    public readonly int Pos;          // source offset

    public Token(Tk type, string text, double num = 0, bool isInt = false, bool idHash = false, int pos = 0)
    {
        Type = type;
        Text = text;
        Num = num;
        IsInteger = isInt;
        IdHash = idHash;
        Pos = pos;
    }

    public bool Is(Tk t) => Type == t;
    public bool IsDelim(char c) => Type == Tk.Delim && Text.Length == 1 && Text[0] == c;
    public bool IsIdent(string s) => Type == Tk.Ident && Text.Equals(s, StringComparison.OrdinalIgnoreCase);
    public override string ToString() => Type switch
    {
        Tk.Ident => Text,
        Tk.Function => Text + "(",
        Tk.AtKeyword => "@" + Text,
        Tk.Hash => "#" + Text,
        Tk.String => "\"" + Text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"",
        Tk.Url => "url(" + Text + ")",
        Tk.Number => Fmt(Num),
        Tk.Percentage => Fmt(Num) + "%",
        Tk.Dimension => Fmt(Num) + Text,
        Tk.Whitespace => " ",
        Tk.Colon => ":",
        Tk.Semicolon => ";",
        Tk.Comma => ",",
        Tk.LBracket => "[",
        Tk.RBracket => "]",
        Tk.LParen => "(",
        Tk.RParen => ")",
        Tk.LBrace => "{",
        Tk.RBrace => "}",
        Tk.Delim => Text,
        _ => "",
    };
    internal static string Fmt(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);
}

/// <summary>CSS Syntax Level 3 tokenizer (comments dropped).</summary>
internal static class Tokenizer
{
    public static List<Token> Tokenize(string s)
    {
        var list = new List<Token>(Math.Max(4, s.Length / 3));
        int i = 0, n = s.Length;
        while (i < n)
        {
            char c = s[i];
            int start = i;
            // comments
            if (c == '/' && i + 1 < n && s[i + 1] == '*')
            {
                int e = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = e < 0 ? n : e + 2;
                continue;
            }
            if (IsWs(c))
            {
                while (i < n && IsWs(s[i]))
                    i++;
                list.Add(new Token(Tk.Whitespace, " ", pos: start));
                continue;
            }
            if (c == '"' || c == '\'')
            {
                list.Add(new Token(Tk.String, ReadString(s, ref i, c), pos: start));
                continue;
            }
            if (c == '#')
            {
                if (i + 1 < n && (IsNameChar(s[i + 1]) || IsEscape(s, i + 1)))
                {
                    i++;
                    bool isId = WouldStartIdent(s, i);
                    list.Add(new Token(Tk.Hash, ReadName(s, ref i), idHash: isId, pos: start));
                }
                else
                {
                    list.Add(new Token(Tk.Delim, "#", pos: start));
                    i++;
                }
                continue;
            }
            if (c == '(')
            {
                list.Add(new Token(Tk.LParen, "(", pos: start));
                i++;
                continue;
            }
            if (c == ')')
            {
                list.Add(new Token(Tk.RParen, ")", pos: start));
                i++;
                continue;
            }
            if (c == '[')
            {
                list.Add(new Token(Tk.LBracket, "[", pos: start));
                i++;
                continue;
            }
            if (c == ']')
            {
                list.Add(new Token(Tk.RBracket, "]", pos: start));
                i++;
                continue;
            }
            if (c == '{')
            {
                list.Add(new Token(Tk.LBrace, "{", pos: start));
                i++;
                continue;
            }
            if (c == '}')
            {
                list.Add(new Token(Tk.RBrace, "}", pos: start));
                i++;
                continue;
            }
            if (c == ',')
            {
                list.Add(new Token(Tk.Comma, ",", pos: start));
                i++;
                continue;
            }
            if (c == ':')
            {
                list.Add(new Token(Tk.Colon, ":", pos: start));
                i++;
                continue;
            }
            if (c == ';')
            {
                list.Add(new Token(Tk.Semicolon, ";", pos: start));
                i++;
                continue;
            }
            if (c == '+' || c == '.' || c == '-')
            {
                if (StartsNumber(s, i))
                {
                    list.Add(ReadNumeric(s, ref i));
                    continue;
                }
                if (c == '-' && i + 2 < n && s[i + 1] == '-' && s[i + 2] == '>')
                {
                    i += 3;
                    continue;
                }   // CDC
                if (c == '-' && WouldStartIdent(s, i))
                {
                    list.Add(ReadIdentLike(s, ref i));
                    continue;
                }
                list.Add(new Token(Tk.Delim, c.ToString(), pos: start));
                i++;
                continue;
            }
            if (char.IsDigit(c))
            {
                list.Add(ReadNumeric(s, ref i));
                continue;
            }
            if (c == '<' && i + 3 < n && s[i + 1] == '!' && s[i + 2] == '-' && s[i + 3] == '-')
            {
                i += 4;
                continue;
            }   // CDO
            if (c == '@')
            {
                i++;
                if (WouldStartIdent(s, i))
                    list.Add(new Token(Tk.AtKeyword, ReadName(s, ref i), pos: start));
                else
                    list.Add(new Token(Tk.Delim, "@", pos: start));
                continue;
            }
            if (c == '\\')
            {
                if (IsEscape(s, i))
                {
                    list.Add(ReadIdentLike(s, ref i));
                    continue;
                }
                list.Add(new Token(Tk.Delim, "\\", pos: start));
                i++;
                continue;
            }
            if (IsNameStart(c))
            {
                list.Add(ReadIdentLike(s, ref i));
                continue;
            }
            list.Add(new Token(Tk.Delim, c.ToString(), pos: start));
            i++;
        }
        return list;
    }

    private static bool IsWs(char c) => c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f';
    private static bool IsNameStart(char c) => char.IsLetter(c) || c == '_' || c >= 0x80;
    private static bool IsNameChar(char c) => IsNameStart(c) || char.IsDigit(c) || c == '-';
    private static bool IsEscape(string s, int i) => i < s.Length && s[i] == '\\' && i + 1 < s.Length && s[i + 1] != '\n';

    private static bool WouldStartIdent(string s, int i)
    {
        if (i >= s.Length)
            return false;
        char c = s[i];
        if (c == '-')
        {
            if (i + 1 >= s.Length)
                return false;
            char d = s[i + 1];
            return IsNameStart(d) || d == '-' || IsEscape(s, i + 1);
        }
        return IsNameStart(c) || IsEscape(s, i);
    }

    private static bool StartsNumber(string s, int i)
    {
        int n = s.Length;
        char c = s[i];
        if (c == '+' || c == '-')
        {
            if (i + 1 >= n)
                return false;
            if (char.IsDigit(s[i + 1]))
                return true;
            return s[i + 1] == '.' && i + 2 < n && char.IsDigit(s[i + 2]);
        }
        if (c == '.')
            return i + 1 < n && char.IsDigit(s[i + 1]);
        return char.IsDigit(c);
    }

    private static string ReadName(string s, ref int i)
    {
        var sb = new StringBuilder();
        while (i < s.Length)
        {
            char c = s[i];
            if (IsNameChar(c))
            {
                sb.Append(c);
                i++;
            }
            else if (IsEscape(s, i))
            {
                i++;
                sb.Append(ReadEscape(s, ref i));
            }
            else
                break;
        }
        return sb.ToString();
    }

    private static string ReadEscape(string s, ref int i)
    {
        // after the backslash
        if (i >= s.Length)
            return "�";
        if (Uri.IsHexDigit(s[i]))
        {
            int st = i;
            while (i < s.Length && i - st < 6 && Uri.IsHexDigit(s[i]))
                i++;
            int cp = int.Parse(s.AsSpan(st, i - st), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            if (i < s.Length && IsWs(s[i]))
                i++;
            if (cp == 0 || cp > 0x10FFFF || (cp >= 0xD800 && cp <= 0xDFFF))
                return "�";
            return char.ConvertFromUtf32(cp);
        }
        return s[i++].ToString();
    }

    private static string ReadString(string s, ref int i, char q)
    {
        i++;
        var sb = new StringBuilder();
        while (i < s.Length)
        {
            char c = s[i];
            if (c == q)
            {
                i++;
                break;
            }
            if (c == '\n')
                break;   // bad string: ends at the newline
            if (c == '\\')
            {
                if (i + 1 < s.Length && s[i + 1] == '\n')
                {
                    i += 2;
                    continue;
                }
                i++;
                sb.Append(ReadEscape(s, ref i));
                continue;
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private static Token ReadNumeric(string s, ref int i)
    {
        int start = i, n = s.Length;
        bool isInt = true;
        if (s[i] == '+' || s[i] == '-')
            i++;
        while (i < n && char.IsDigit(s[i]))
            i++;
        if (i + 1 < n && s[i] == '.' && char.IsDigit(s[i + 1]))
        {
            isInt = false;
            i++;
            while (i < n && char.IsDigit(s[i]))
                i++;
        }
        if (i < n && (s[i] == 'e' || s[i] == 'E'))
        {
            int j = i + 1;
            if (j < n && (s[j] == '+' || s[j] == '-'))
                j++;
            if (j < n && char.IsDigit(s[j]))
            {
                isInt = false;
                i = j;
                while (i < n && char.IsDigit(s[i]))
                    i++;
            }
        }
        double v = double.Parse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (i < n && s[i] == '%')
        {
            i++;
            return new Token(Tk.Percentage, "%", v, pos: start);
        }
        if (WouldStartIdent(s, i))
        {
            var unit = ReadName(s, ref i);
            return new Token(Tk.Dimension, unit.ToLowerInvariant(), v, isInt, pos: start);
        }
        return new Token(Tk.Number, "", v, isInt, pos: start);
    }

    private static Token ReadIdentLike(string s, ref int i)
    {
        int start = i;
        var name = ReadName(s, ref i);
        if (i < s.Length && s[i] == '(')
        {
            i++;
            if (name.Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                // url( unquoted ) is one token; url("…") is a function with a string argument
                int j = i;
                while (j < s.Length && IsWs(s[j]))
                    j++;
                if (j < s.Length && (s[j] == '"' || s[j] == '\''))
                    return new Token(Tk.Function, "url", pos: start);
                i = j;
                var sb = new StringBuilder();
                while (i < s.Length && s[i] != ')')
                {
                    if (IsWs(s[i]))
                    {
                        while (i < s.Length && IsWs(s[i]))
                            i++;
                        if (i < s.Length && s[i] != ')')
                        {
                            while (i < s.Length && s[i] != ')')
                                i++;
                            if (i < s.Length)
                                i++;
                            return new Token(Tk.BadUrl, sb.ToString(), pos: start);
                        }
                        break;
                    }
                    if (s[i] == '\\' && IsEscape(s, i))
                    {
                        i++;
                        sb.Append(ReadEscape(s, ref i));
                        continue;
                    }
                    sb.Append(s[i]);
                    i++;
                }
                if (i < s.Length)
                    i++;
                return new Token(Tk.Url, sb.ToString(), pos: start);
            }
            return new Token(Tk.Function, name.ToLowerInvariant(), pos: start);
        }
        return new Token(Tk.Ident, name, pos: start);
    }

    /// <summary>Serialise tokens back to CSS text.</summary>
    public static string Serialize(IReadOnlyList<Token> tokens, int start = 0, int end = -1)
    {
        if (end < 0)
            end = tokens.Count;
        var sb = new StringBuilder();
        for (int i = start; i < end; i++)
        {
            var t = tokens[i];
            if (t.Type == Tk.Whitespace)
            {
                if (sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '(' && i + 1 < end && tokens[i + 1].Type != Tk.RParen && tokens[i + 1].Type != Tk.Comma)
                    sb.Append(' ');
                continue;
            }
            if (t.Type == Tk.Comma)
            {
                sb.Append(", ");
                while (i + 1 < end && tokens[i + 1].Type == Tk.Whitespace)
                    i++;
                continue;
            }
            sb.Append(t.ToString());
        }
        return sb.ToString().Trim();
    }
}

/// <summary>A cursor over a token list (skips whitespace on request).</summary>
internal sealed class TokenStream
{
    public readonly List<Token> T;
    public int Pos;
    public readonly int End;
    public TokenStream(List<Token> tokens, int start = 0, int end = -1)
    {
        T = tokens;
        Pos = start;
        End = end < 0 ? tokens.Count : end;
    }
    public TokenStream(string s) : this(Tokenizer.Tokenize(s)) { }

    public bool AtEnd => Pos >= End;
    public Token Peek => Pos < End ? T[Pos] : new Token(Tk.EOF, "");
    public Token PeekAt(int k) => Pos + k < End ? T[Pos + k] : new Token(Tk.EOF, "");
    public Token Next() => Pos < End ? T[Pos++] : new Token(Tk.EOF, "");
    public void SkipWs()
    {
        while (Pos < End && T[Pos].Type == Tk.Whitespace)
            Pos++;
    }
    public bool AtEndSkipWs
    {
        get
        {
            SkipWs();
            return AtEnd;
        }
    }

    /// <summary>Index just past the block / function starting at <paramref name="open"/> (which is a ( [ { or function token).</summary>
    public static int SkipBlock(List<Token> t, int open, int end)
    {
        int depth = 0;
        for (int i = open; i < end; i++)
        {
            var ty = t[i].Type;
            if (ty is Tk.LParen or Tk.LBracket or Tk.LBrace or Tk.Function)
                depth++;
            else if (ty is Tk.RParen or Tk.RBracket or Tk.RBrace)
            {
                depth--;
                if (depth == 0)
                    return i + 1;
            }
        }
        return end;
    }

    /// <summary>Split [start,end) on top-level commas.</summary>
    public static List<(int s, int e)> SplitCommas(List<Token> t, int start, int end)
    {
        var parts = new List<(int, int)>();
        int depth = 0, s = start;
        for (int i = start; i < end; i++)
        {
            var ty = t[i].Type;
            if (ty is Tk.LParen or Tk.LBracket or Tk.LBrace or Tk.Function)
                depth++;
            else if (ty is Tk.RParen or Tk.RBracket or Tk.RBrace)
                depth--;
            else if (ty == Tk.Comma && depth == 0)
            {
                parts.Add((s, i));
                s = i + 1;
            }
        }
        parts.Add((s, end));
        return parts;
    }
}

using System.Globalization;

namespace BdvEngine;

/// <summary>
/// A CSS colour as the HTML canvas stores it: 8-bit sRGB channels plus a float alpha (0..1).
/// <see cref="TryParse"/> accepts everything Chrome accepts for <c>fillStyle</c> in practice:
/// <c>#rgb #rgba #rrggbb #rrggbbaa</c>, <c>rgb()/rgba()</c> (comma or space syntax, <c>/ alpha</c>, percentages),
/// <c>hsl()/hsla()</c>, <c>hwb()</c>, the 148 named colours, <c>transparent</c> and <c>currentcolor</c> (black).
/// </summary>
public readonly struct CssColor : IEquatable<CssColor>
{
    public readonly byte R, G, B;
    /// <summary>Alpha 0..1 (not quantised — Chrome keeps float alpha for gradients; solid fills round it).</summary>
    public readonly float A;

    public CssColor(byte r, byte g, byte b, float a = 1f)
    {
        R = r;
        G = g;
        B = b;
        A = Math.Clamp(float.IsNaN(a) ? 0 : a, 0f, 1f);
    }

    public static readonly CssColor Black = new(0, 0, 0, 1f);
    public static readonly CssColor Transparent = new(0, 0, 0, 0f);

    /// <summary>8-bit alpha as Skia's <c>SkColor</c> holds it (round half up).</summary>
    public int A8 => (int)(A * 255f + 0.5f);

    public bool Equals(CssColor o) => R == o.R && G == o.G && B == o.B && A == o.A;
    public override bool Equals(object? obj) => obj is CssColor c && Equals(c);
    public override int GetHashCode() => HashCode.Combine(R, G, B, A);

    /// <summary>Canvas serialisation: <c>#rrggbb</c> when opaque, else <c>rgba(r, g, b, a)</c>.</summary>
    public override string ToString()
    {
        if (A >= 1f)
            return $"#{R:x2}{G:x2}{B:x2}";
        // Chrome prints the shortest decimal that maps back to the same 8-bit alpha ("0.5" for #…80, "0.3").
        int a8 = A8;
        string text = "0";
        for (int digits = 1; digits <= 4; digits++)
        {
            double a = Math.Round(a8 / 255.0, digits, MidpointRounding.AwayFromZero);
            if ((int)(a * 255 + 0.5) == a8)
            {
                text = a.ToString("0.####", CultureInfo.InvariantCulture);
                break;
            }
        }
        return $"rgba({R}, {G}, {B}, {text})";
    }

    /// <summary>Parse a CSS colour; throws on invalid input (assigning an invalid string to a canvas style is ignored instead).</summary>
    public static CssColor Parse(string s) => TryParse(s, out var c) ? c : throw new FormatException($"invalid CSS colour '{s}'");

    // [malleus-perf2] parsed colours by string (a canvas repainted every frame sets the same literals again and again: "#5a524a",
    // "rgba(255,190,90,0)" — each parse split and lowered strings).
    // [perf-canvas] A lock-free direct-mapped cache (was a ConcurrentDictionary whose `.Count` on every miss took all of its
    // locks: 17 % lock contention on the title's key art, which builds "rgba(…, k)" strings per frame). A slot holds an
    // immutable entry, replaced by one reference write; readers compare the key and take the value — no lock, no count, safe
    // on any thread (canvases paint on workers too). A string that hashes to a taken slot just evicts it.
    private sealed class Parsed
    {
        public readonly string Key; public readonly CssColor Color; public Parsed(string k, CssColor c)
        {
            Key = k;
            Color = c;
        }
    }
    private const int ParsedSlots = 4096;   // a power of two
    private static readonly Parsed?[] _parsed = new Parsed?[ParsedSlots];

    public static bool TryParse(string? text, out CssColor color)
    {
        color = default;
        if (text == null)
            return false;
        ref Parsed? slot = ref _parsed[text.GetHashCode() & (ParsedSlots - 1)];
        var e = Volatile.Read(ref slot);
        if (e != null && (ReferenceEquals(e.Key, text) || string.Equals(e.Key, text, StringComparison.Ordinal)))
        {
            color = e.Color;
            return true;
        }
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (!TryParseUncached(text, out color))
            return false;
        Volatile.Write(ref slot, new Parsed(text, color));
        return true;
    }

    private static bool TryParseUncached(string text, out CssColor color)
    {
        color = default;
        var s = text.Trim();
        if (s[0] == '#')
            return ParseHex(s.AsSpan(1), out color);
        int paren = s.IndexOf('(');
        if (paren > 0 && s[^1] == ')')
        {
            var fn = s[..paren].Trim().ToLowerInvariant();
            var args = s.Substring(paren + 1, s.Length - paren - 2);
            return fn switch
            {
                "rgb" or "rgba" => ParseRgb(args, out color),
                "hsl" or "hsla" => ParseHsl(args, out color),
                "hwb" => ParseHwb(args, out color),
                _ => false,
            };
        }
        var key = s.ToLowerInvariant();
        if (key == "transparent")
        {
            color = Transparent;
            return true;
        }
        if (key == "currentcolor")
        {
            color = Black;
            return true;
        }
        if (Named.TryGetValue(key, out uint v))
        {
            color = new CssColor((byte)(v >> 16), (byte)(v >> 8), (byte)v, 1f);
            return true;
        }
        return false;
    }

    private static int Hex(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    private static bool ParseHex(ReadOnlySpan<char> h, out CssColor color)
    {
        color = default;
        foreach (var ch in h)
        if (Hex(ch) < 0)
            return false;
        switch (h.Length)
        {
            case 3:
            case 4:
                {
                    int r = Hex(h[0]) * 17, g = Hex(h[1]) * 17, b = Hex(h[2]) * 17, a = h.Length == 4 ? Hex(h[3]) * 17 : 255;
                    color = new CssColor((byte)r, (byte)g, (byte)b, a / 255f);
                    return true;
                }
            case 6:
            case 8:
                {
                    int r = Hex(h[0]) * 16 + Hex(h[1]), g = Hex(h[2]) * 16 + Hex(h[3]), b = Hex(h[4]) * 16 + Hex(h[5]);
                    int a = h.Length == 8 ? Hex(h[6]) * 16 + Hex(h[7]) : 255;
                    color = new CssColor((byte)r, (byte)g, (byte)b, a / 255f);
                    return true;
                }
        }
        return false;
    }

    /// <summary>Split "a, b, c / d" or "a b c / d" into components; returns null on syntax error.</summary>
    private static List<string>? SplitArgs(string args, out bool hasSlashAlpha)
    {
        hasSlashAlpha = false;
        var parts = new List<string>();
        string main = args;
        int slash = args.IndexOf('/');
        string? alpha = null;
        if (slash >= 0)
        {
            main = args[..slash];
            alpha = args[(slash + 1)..].Trim();
            hasSlashAlpha = true;
        }
        if (main.Contains(','))
        {
            foreach (var p in main.Split(','))
                parts.Add(p.Trim());
            if (hasSlashAlpha)
                return null;   // legacy comma syntax can't take "/ a"
        }
        else
        foreach (var p in main.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            parts.Add(p.Trim());
        if (alpha != null)
            parts.Add(alpha);
        foreach (var p in parts)
        if (p.Length == 0)
            return null;
        return parts;
    }

    private static bool Num(string s, out double v, out bool percent)
    {
        percent = s.EndsWith('%');
        var t = percent ? s[..^1] : s;
        if (t.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            v = 0;
            return true;
        }
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
    }

    private static bool Alpha(string s, out float a)
    {
        a = 1;
        if (!Num(s, out var v, out var pct))
            return false;
        a = (float)Math.Clamp(pct ? v / 100 : v, 0, 1);
        return true;
    }

    private static byte Channel(double v) => (byte)Math.Clamp((int)Math.Round(v + 1e-9, MidpointRounding.AwayFromZero), 0, 255);

    private static bool ParseRgb(string args, out CssColor color)
    {
        color = default;
        var p = SplitArgs(args, out _);
        if (p == null || p.Count < 3 || p.Count > 4)
            return false;
        Span<double> c = stackalloc double[3];
        for (int i = 0; i < 3; i++)
        {
            if (!Num(p[i], out var v, out var pct))
                return false;
            c[i] = pct ? v * 2.55 : v;
        }
        float a = 1;
        if (p.Count == 4 && !Alpha(p[3], out a))
            return false;
        color = new CssColor(Channel(c[0]), Channel(c[1]), Channel(c[2]), a);
        return true;
    }

    private static double Hue(string s)
    {
        s = s.Trim().ToLowerInvariant();
        double mul = 1;
        if (s.EndsWith("deg"))
            s = s[..^3];
        else if (s.EndsWith("grad"))
        {
            s = s[..^4];
            mul = 0.9;
        }
        else if (s.EndsWith("rad"))
        {
            s = s[..^3];
            mul = 180 / Math.PI;
        }
        else if (s.EndsWith("turn"))
        {
            s = s[..^4];
            mul = 360;
        }
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v * mul : double.NaN;
    }

    internal static (double r, double g, double b) HslToRgb(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360 / 360;
        double F(double n)
        {
            double k = (n + h * 12) % 12;
            double a = s * Math.Min(l, 1 - l);
            return l - a * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1));
        }
        return (F(0), F(8), F(4));
    }

    private static bool ParseHsl(string args, out CssColor color)
    {
        color = default;
        var p = SplitArgs(args, out _);
        if (p == null || p.Count < 3 || p.Count > 4)
            return false;
        double h = Hue(p[0]);
        if (double.IsNaN(h))
            return false;
        if (!Num(p[1], out var sat, out _) || !Num(p[2], out var lig, out _))
            return false;
        float a = 1;
        if (p.Count == 4 && !Alpha(p[3], out a))
            return false;
        var (r, g, b) = HslToRgb(h, Math.Clamp(sat / 100, 0, 1), Math.Clamp(lig / 100, 0, 1));
        color = new CssColor(Channel(r * 255), Channel(g * 255), Channel(b * 255), a);
        return true;
    }

    private static bool ParseHwb(string args, out CssColor color)
    {
        color = default;
        var p = SplitArgs(args, out _);
        if (p == null || p.Count < 3 || p.Count > 4)
            return false;
        double h = Hue(p[0]);
        if (double.IsNaN(h))
            return false;
        if (!Num(p[1], out var w, out _) || !Num(p[2], out var bl, out _))
            return false;
        w = Math.Clamp(w / 100, 0, 1);
        bl = Math.Clamp(bl / 100, 0, 1);
        float a = 1;
        if (p.Count == 4 && !Alpha(p[3], out a))
            return false;
        double r, g, b;
        if (w + bl >= 1)
        {
            r = g = b = w / (w + bl);
        }
        else
        {
            (r, g, b) = HslToRgb(h, 1, 0.5);
            r = r * (1 - w - bl) + w;
            g = g * (1 - w - bl) + w;
            b = b * (1 - w - bl) + w;
        }
        color = new CssColor(Channel(r * 255), Channel(g * 255), Channel(b * 255), a);
        return true;
    }

    private static readonly Dictionary<string, uint> Named = new()
    {
        ["aliceblue"] = 0xf0f8ff,
        ["antiquewhite"] = 0xfaebd7,
        ["aqua"] = 0x00ffff,
        ["aquamarine"] = 0x7fffd4,
        ["azure"] = 0xf0ffff,
        ["beige"] = 0xf5f5dc,
        ["bisque"] = 0xffe4c4,
        ["black"] = 0x000000,
        ["blanchedalmond"] = 0xffebcd,
        ["blue"] = 0x0000ff,
        ["blueviolet"] = 0x8a2be2,
        ["brown"] = 0xa52a2a,
        ["burlywood"] = 0xdeb887,
        ["cadetblue"] = 0x5f9ea0,
        ["chartreuse"] = 0x7fff00,
        ["chocolate"] = 0xd2691e,
        ["coral"] = 0xff7f50,
        ["cornflowerblue"] = 0x6495ed,
        ["cornsilk"] = 0xfff8dc,
        ["crimson"] = 0xdc143c,
        ["cyan"] = 0x00ffff,
        ["darkblue"] = 0x00008b,
        ["darkcyan"] = 0x008b8b,
        ["darkgoldenrod"] = 0xb8860b,
        ["darkgray"] = 0xa9a9a9,
        ["darkgreen"] = 0x006400,
        ["darkgrey"] = 0xa9a9a9,
        ["darkkhaki"] = 0xbdb76b,
        ["darkmagenta"] = 0x8b008b,
        ["darkolivegreen"] = 0x556b2f,
        ["darkorange"] = 0xff8c00,
        ["darkorchid"] = 0x9932cc,
        ["darkred"] = 0x8b0000,
        ["darksalmon"] = 0xe9967a,
        ["darkseagreen"] = 0x8fbc8f,
        ["darkslateblue"] = 0x483d8b,
        ["darkslategray"] = 0x2f4f4f,
        ["darkslategrey"] = 0x2f4f4f,
        ["darkturquoise"] = 0x00ced1,
        ["darkviolet"] = 0x9400d3,
        ["deeppink"] = 0xff1493,
        ["deepskyblue"] = 0x00bfff,
        ["dimgray"] = 0x696969,
        ["dimgrey"] = 0x696969,
        ["dodgerblue"] = 0x1e90ff,
        ["firebrick"] = 0xb22222,
        ["floralwhite"] = 0xfffaf0,
        ["forestgreen"] = 0x228b22,
        ["fuchsia"] = 0xff00ff,
        ["gainsboro"] = 0xdcdcdc,
        ["ghostwhite"] = 0xf8f8ff,
        ["gold"] = 0xffd700,
        ["goldenrod"] = 0xdaa520,
        ["gray"] = 0x808080,
        ["green"] = 0x008000,
        ["greenyellow"] = 0xadff2f,
        ["grey"] = 0x808080,
        ["honeydew"] = 0xf0fff0,
        ["hotpink"] = 0xff69b4,
        ["indianred"] = 0xcd5c5c,
        ["indigo"] = 0x4b0082,
        ["ivory"] = 0xfffff0,
        ["khaki"] = 0xf0e68c,
        ["lavender"] = 0xe6e6fa,
        ["lavenderblush"] = 0xfff0f5,
        ["lawngreen"] = 0x7cfc00,
        ["lemonchiffon"] = 0xfffacd,
        ["lightblue"] = 0xadd8e6,
        ["lightcoral"] = 0xf08080,
        ["lightcyan"] = 0xe0ffff,
        ["lightgoldenrodyellow"] = 0xfafad2,
        ["lightgray"] = 0xd3d3d3,
        ["lightgreen"] = 0x90ee90,
        ["lightgrey"] = 0xd3d3d3,
        ["lightpink"] = 0xffb6c1,
        ["lightsalmon"] = 0xffa07a,
        ["lightseagreen"] = 0x20b2aa,
        ["lightskyblue"] = 0x87cefa,
        ["lightslategray"] = 0x778899,
        ["lightslategrey"] = 0x778899,
        ["lightsteelblue"] = 0xb0c4de,
        ["lightyellow"] = 0xffffe0,
        ["lime"] = 0x00ff00,
        ["limegreen"] = 0x32cd32,
        ["linen"] = 0xfaf0e6,
        ["magenta"] = 0xff00ff,
        ["maroon"] = 0x800000,
        ["mediumaquamarine"] = 0x66cdaa,
        ["mediumblue"] = 0x0000cd,
        ["mediumorchid"] = 0xba55d3,
        ["mediumpurple"] = 0x9370db,
        ["mediumseagreen"] = 0x3cb371,
        ["mediumslateblue"] = 0x7b68ee,
        ["mediumspringgreen"] = 0x00fa9a,
        ["mediumturquoise"] = 0x48d1cc,
        ["mediumvioletred"] = 0xc71585,
        ["midnightblue"] = 0x191970,
        ["mintcream"] = 0xf5fffa,
        ["mistyrose"] = 0xffe4e1,
        ["moccasin"] = 0xffe4b5,
        ["navajowhite"] = 0xffdead,
        ["navy"] = 0x000080,
        ["oldlace"] = 0xfdf5e6,
        ["olive"] = 0x808000,
        ["olivedrab"] = 0x6b8e23,
        ["orange"] = 0xffa500,
        ["orangered"] = 0xff4500,
        ["orchid"] = 0xda70d6,
        ["palegoldenrod"] = 0xeee8aa,
        ["palegreen"] = 0x98fb98,
        ["paleturquoise"] = 0xafeeee,
        ["palevioletred"] = 0xdb7093,
        ["papayawhip"] = 0xffefd5,
        ["peachpuff"] = 0xffdab9,
        ["peru"] = 0xcd853f,
        ["pink"] = 0xffc0cb,
        ["plum"] = 0xdda0dd,
        ["powderblue"] = 0xb0e0e6,
        ["purple"] = 0x800080,
        ["rebeccapurple"] = 0x663399,
        ["red"] = 0xff0000,
        ["rosybrown"] = 0xbc8f8f,
        ["royalblue"] = 0x4169e1,
        ["saddlebrown"] = 0x8b4513,
        ["salmon"] = 0xfa8072,
        ["sandybrown"] = 0xf4a460,
        ["seagreen"] = 0x2e8b57,
        ["seashell"] = 0xfff5ee,
        ["sienna"] = 0xa0522d,
        ["silver"] = 0xc0c0c0,
        ["skyblue"] = 0x87ceeb,
        ["slateblue"] = 0x6a5acd,
        ["slategray"] = 0x708090,
        ["slategrey"] = 0x708090,
        ["snow"] = 0xfffafa,
        ["springgreen"] = 0x00ff7f,
        ["steelblue"] = 0x4682b4,
        ["tan"] = 0xd2b48c,
        ["teal"] = 0x008080,
        ["thistle"] = 0xd8bfd8,
        ["tomato"] = 0xff6347,
        ["turquoise"] = 0x40e0d0,
        ["violet"] = 0xee82ee,
        ["wheat"] = 0xf5deb3,
        ["white"] = 0xffffff,
        ["whitesmoke"] = 0xf5f5f5,
        ["yellow"] = 0xffff00,
        ["yellowgreen"] = 0x9acd32,
    };
}

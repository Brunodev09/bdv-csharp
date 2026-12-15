using System.Globalization;
using System.Text.RegularExpressions;

namespace BdvEngine.Three;

/// <summary>three.js <c>ColorManagement</c>: working space is linear sRGB; hex / CSS / HSL inputs are sRGB
/// and are linearised on the way in (exactly three's r152+ behaviour).</summary>
public static class ColorManagement
{
    public static bool enabled = true;
    public static string workingColorSpace = THREE.LinearSRGBColorSpace;

    public static Color convert(Color color, string source, string target)
    {
        if (!enabled || source == target || string.IsNullOrEmpty(source) || string.IsNullOrEmpty(target))
            return color;
        if (source == THREE.SRGBColorSpace)
        {
            color.r = SRGBToLinear(color.r);
            color.g = SRGBToLinear(color.g);
            color.b = SRGBToLinear(color.b);
        }
        if (target == THREE.SRGBColorSpace)
        {
            color.r = LinearToSRGB(color.r);
            color.g = LinearToSRGB(color.g);
            color.b = LinearToSRGB(color.b);
        }
        return color;
    }
    public static Color workingToColorSpace(Color color, string target) => convert(color, workingColorSpace, target);
    public static Color colorSpaceToWorking(Color color, string source) => convert(color, source, workingColorSpace);
    public static string getTransfer(string colorSpace) => colorSpace == THREE.SRGBColorSpace ? THREE.SRGBTransfer : THREE.LinearTransfer;
    public static Vector3 getLuminanceCoefficients(Vector3 target, string? colorSpace = null) => target.set(0.2126, 0.7152, 0.0722);

    public static double SRGBToLinear(double c) => c < 0.04045 ? c * 0.0773993808 : System.Math.Pow(c * 0.9478672986 + 0.0521327014, 2.4);
    public static double LinearToSRGB(double c) => c < 0.0031308 ? c * 12.92 : 1.055 * System.Math.Pow(c, 0.41666) - 0.055;
}

/// <summary>HSL triple for <see cref="Color.getHSL"/> (three passes <c>{ h, s, l }</c>).</summary>
public class HSL
{
    public double h, s, l;
}

/// <summary>
/// three.js <c>Color</c>: linear-sRGB working-space floats. <c>new Color(0xff8800)</c>, <c>new Color("#ff8800")</c>,
/// <c>new Color("rgb(255,136,0)")</c>, <c>new Color("orange")</c> and <c>setHSL</c> treat their input as sRGB and convert,
/// so <c>color.r</c> is LINEAR — exactly like three. Ints and strings convert implicitly (<c>material.color = 0xff0000</c>).
/// </summary>
public class Color
{
    public double r = 1, g = 1, b = 1;
    public bool isColor => true;

    public Color()
    {
    }
    public Color(int hex) => setHex(hex);
    public Color(uint hex) => setHex(hex);
    public Color(long hex) => setHex(hex);
    public Color(double hex) => setHex(hex);
    public Color(string style) => setStyle(style);
    public Color(Color c) => copy(c);
    public Color(double r, double g, double b) => setRGB(r, g, b);

    public static implicit operator Color(int hex) => new(hex);
    public static implicit operator Color(uint hex) => new(hex);
    public static implicit operator Color(string style) => new(style);

    public Color set(Color c) => copy(c);
    public Color set(int hex) => setHex(hex);
    public Color set(uint hex) => setHex(hex);
    public Color set(double hex) => setHex(hex);
    public Color set(string style) => setStyle(style);
    public Color set(double r, double g, double b) => setRGB(r, g, b);
    public Color setScalar(double s)
    {
        r = s;
        g = s;
        b = s;
        return this;
    }

    public Color setHex(double hex, string colorSpace = THREE.SRGBColorSpace)
    {
        long h = (long)System.Math.Floor(hex);
        r = ((h >> 16) & 255) / 255.0;
        g = ((h >> 8) & 255) / 255.0;
        b = (h & 255) / 255.0;
        ColorManagement.colorSpaceToWorking(this, colorSpace);
        return this;
    }
    public Color setRGB(double r, double g, double b, string? colorSpace = null)
    {
        this.r = r;
        this.g = g;
        this.b = b;
        ColorManagement.colorSpaceToWorking(this, colorSpace ?? ColorManagement.workingColorSpace);
        return this;
    }
    private static double Hue2Rgb(double p, double q, double t)
    {
        if (t < 0)
            t += 1;
        if (t > 1)
            t -= 1;
        if (t < 1.0 / 6)
            return p + (q - p) * 6 * t;
        if (t < 1.0 / 2)
            return q;
        if (t < 2.0 / 3)
            return p + (q - p) * 6 * (2.0 / 3 - t);
        return p;
    }
    public Color setHSL(double h, double s, double l, string? colorSpace = null)
    {
        h = MathUtils.euclideanModulo(h, 1);
        s = MathUtils.clamp(s, 0, 1);
        l = MathUtils.clamp(l, 0, 1);
        if (s == 0)
            r = g = b = l;
        else
        {
            double p = l <= 0.5 ? l * (1 + s) : l + s - l * s, q = 2 * l - p;
            r = Hue2Rgb(q, p, h + 1.0 / 3);
            g = Hue2Rgb(q, p, h);
            b = Hue2Rgb(q, p, h - 1.0 / 3);
        }
        ColorManagement.colorSpaceToWorking(this, colorSpace ?? ColorManagement.workingColorSpace);
        return this;
    }

    private static readonly Regex _fn = new(@"^(\w+)\(([^\)]*)\)", RegexOptions.Compiled);
    private static readonly Regex _rgb = new(@"^\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*(?:,\s*(\d*\.?\d+)\s*)?$", RegexOptions.Compiled);
    private static readonly Regex _rgbPct = new(@"^\s*(\d+)\%\s*,\s*(\d+)\%\s*,\s*(\d+)\%\s*(?:,\s*(\d*\.?\d+)\s*)?$", RegexOptions.Compiled);
    private static readonly Regex _hsl = new(@"^\s*(\d*\.?\d+)\s*,\s*(\d*\.?\d+)\%\s*,\s*(\d*\.?\d+)\%\s*(?:,\s*(\d*\.?\d+)\s*)?$", RegexOptions.Compiled);
    private static readonly Regex _hex = new(@"^\#([A-Fa-f\d]+)$", RegexOptions.Compiled);
    private static double PF(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    public Color setStyle(string style, string colorSpace = THREE.SRGBColorSpace)
    {
        Match m;
        if ((m = _fn.Match(style)).Success)
        {
            string name = m.Groups[1].Value, comps = m.Groups[2].Value;
            Match c;
            switch (name)
            {
                case "rgb":
                case "rgba":
                    if ((c = _rgb.Match(comps)).Success)
                        return setRGB(System.Math.Min(255, int.Parse(c.Groups[1].Value)) / 255.0, System.Math.Min(255, int.Parse(c.Groups[2].Value)) / 255.0,
                                      System.Math.Min(255, int.Parse(c.Groups[3].Value)) / 255.0, colorSpace);
                    if ((c = _rgbPct.Match(comps)).Success)
                        return setRGB(System.Math.Min(100, int.Parse(c.Groups[1].Value)) / 100.0, System.Math.Min(100, int.Parse(c.Groups[2].Value)) / 100.0,
                                      System.Math.Min(100, int.Parse(c.Groups[3].Value)) / 100.0, colorSpace);
                    break;
                case "hsl":
                case "hsla":
                    if ((c = _hsl.Match(comps)).Success)
                        return setHSL(PF(c.Groups[1].Value) / 360, PF(c.Groups[2].Value) / 100, PF(c.Groups[3].Value) / 100, colorSpace);
                    break;
                default:
                    System.Console.WriteLine("THREE.Color: Unknown color model " + style);
                    break;
            }
        }
        else if ((m = _hex.Match(style)).Success)
        {
            string hex = m.Groups[1].Value;
            if (hex.Length == 3)
                return setRGB(Convert.ToInt32(hex[0].ToString(), 16) / 15.0, Convert.ToInt32(hex[1].ToString(), 16) / 15.0, Convert.ToInt32(hex[2].ToString(), 16) / 15.0, colorSpace);
            if (hex.Length == 6)
                return setHex(Convert.ToInt32(hex, 16), colorSpace);
            System.Console.WriteLine("THREE.Color: Invalid hex color " + style);
        }
        else if (!string.IsNullOrEmpty(style))
            return setColorName(style, colorSpace);
        return this;
    }

    public Color setColorName(string style, string colorSpace = THREE.SRGBColorSpace)
    {
        if (NAMES.TryGetValue(style.ToLowerInvariant(), out int hex))
            setHex(hex, colorSpace);
        else
            System.Console.WriteLine("THREE.Color: Unknown color " + style);
        return this;
    }

    public virtual Color clone() => new Color().copy(this);
    public Color copy(Color c)
    {
        r = c.r;
        g = c.g;
        b = c.b;
        return this;
    }
    public Color copySRGBToLinear(Color c)
    {
        r = ColorManagement.SRGBToLinear(c.r);
        g = ColorManagement.SRGBToLinear(c.g);
        b = ColorManagement.SRGBToLinear(c.b);
        return this;
    }
    public Color copyLinearToSRGB(Color c)
    {
        r = ColorManagement.LinearToSRGB(c.r);
        g = ColorManagement.LinearToSRGB(c.g);
        b = ColorManagement.LinearToSRGB(c.b);
        return this;
    }
    public Color convertSRGBToLinear() => copySRGBToLinear(this);
    public Color convertLinearToSRGB() => copyLinearToSRGB(this);

    public int getHex(string colorSpace = THREE.SRGBColorSpace)
    {
        ColorManagement.workingToColorSpace(_color.copy(this), colorSpace);
        return (int)(JsMath.round(MathUtils.clamp(_color.r * 255, 0, 255)) * 65536 + JsMath.round(MathUtils.clamp(_color.g * 255, 0, 255)) * 256 + JsMath.round(MathUtils.clamp(_color.b * 255, 0, 255)));
    }
    public string getHexString(string colorSpace = THREE.SRGBColorSpace) => getHex(colorSpace).ToString("x6");
    public HSL getHSL(HSL target, string? colorSpace = null)
    {
        ColorManagement.workingToColorSpace(_color.copy(this), colorSpace ?? ColorManagement.workingColorSpace);
        double r0 = _color.r, g0 = _color.g, b0 = _color.b;
        double max = System.Math.Max(r0, System.Math.Max(g0, b0)), min = System.Math.Min(r0, System.Math.Min(g0, b0));
        double hue = 0, sat, light = (min + max) / 2.0;
        if (min == max)
        {
            hue = 0;
            sat = 0;
        }
        else
        {
            double delta = max - min;
            sat = light <= 0.5 ? delta / (max + min) : delta / (2 - max - min);
            if (max == r0)
                hue = (g0 - b0) / delta + (g0 < b0 ? 6 : 0);
            else if (max == g0)
                hue = (b0 - r0) / delta + 2;
            else
                hue = (r0 - g0) / delta + 4;
            hue /= 6;
        }
        target.h = hue;
        target.s = sat;
        target.l = light;
        return target;
    }
    public Color getRGB(Color target, string? colorSpace = null)
    {
        ColorManagement.workingToColorSpace(_color.copy(this), colorSpace ?? ColorManagement.workingColorSpace);
        target.r = _color.r;
        target.g = _color.g;
        target.b = _color.b;
        return target;
    }
    public string getStyle(string colorSpace = THREE.SRGBColorSpace)
    {
        ColorManagement.workingToColorSpace(_color.copy(this), colorSpace);
        if (colorSpace != THREE.SRGBColorSpace)
            return $"color({colorSpace} {_color.r.ToString("F3", CultureInfo.InvariantCulture)} {_color.g.ToString("F3", CultureInfo.InvariantCulture)} {_color.b.ToString("F3", CultureInfo.InvariantCulture)})";
        return $"rgb({JsMath.round(_color.r * 255)},{JsMath.round(_color.g * 255)},{JsMath.round(_color.b * 255)})";
    }
    public Color offsetHSL(double h, double s, double l)
    {
        getHSL(_hslA);
        return setHSL(_hslA.h + h, _hslA.s + s, _hslA.l + l);
    }
    public Color add(Color c)
    {
        r += c.r;
        g += c.g;
        b += c.b;
        return this;
    }
    public Color addColors(Color c1, Color c2)
    {
        r = c1.r + c2.r;
        g = c1.g + c2.g;
        b = c1.b + c2.b;
        return this;
    }
    public Color addScalar(double s)
    {
        r += s;
        g += s;
        b += s;
        return this;
    }
    public Color sub(Color c)
    {
        r = System.Math.Max(0, r - c.r);
        g = System.Math.Max(0, g - c.g);
        b = System.Math.Max(0, b - c.b);
        return this;
    }
    public Color multiply(Color c)
    {
        r *= c.r;
        g *= c.g;
        b *= c.b;
        return this;
    }
    public Color multiplyScalar(double s)
    {
        r *= s;
        g *= s;
        b *= s;
        return this;
    }
    public Color lerp(Color c, double a)
    {
        r += (c.r - r) * a;
        g += (c.g - g) * a;
        b += (c.b - b) * a;
        return this;
    }
    public Color lerpColors(Color c1, Color c2, double a)
    {
        r = c1.r + (c2.r - c1.r) * a;
        g = c1.g + (c2.g - c1.g) * a;
        b = c1.b + (c2.b - c1.b) * a;
        return this;
    }
    public Color lerpHSL(Color c, double a)
    {
        getHSL(_hslA);
        c.getHSL(_hslB);
        return setHSL(MathUtils.lerp(_hslA.h, _hslB.h, a), MathUtils.lerp(_hslA.s, _hslB.s, a), MathUtils.lerp(_hslA.l, _hslB.l, a));
    }
    public Color setFromVector3(Vector3 v)
    {
        r = v.x;
        g = v.y;
        b = v.z;
        return this;
    }
    public Color applyMatrix3(Matrix3 m)
    {
        double r0 = r, g0 = g, b0 = b;
        var e = m.elements;
        r = e[0] * r0 + e[3] * g0 + e[6] * b0;
        g = e[1] * r0 + e[4] * g0 + e[7] * b0;
        b = e[2] * r0 + e[5] * g0 + e[8] * b0;
        return this;
    }
    public bool equals(Color c) => c.r == r && c.g == g && c.b == b;
    public Color fromArray(IList<double> a, int o = 0)
    {
        r = a[o];
        g = a[o + 1];
        b = a[o + 2];
        return this;
    }
    public Color fromArray(IList<float> a, int o = 0)
    {
        r = a[o];
        g = a[o + 1];
        b = a[o + 2];
        return this;
    }
    public Color fromArray(TypedArray a, int o = 0)
    {
        r = a[o];
        g = a[o + 1];
        b = a[o + 2];
        return this;
    }
    public double[] toArray() => new[] { r, g, b };
    public IList<double> toArray(IList<double> a, int o = 0)
    {
        JsArr.Set(a, o, r);
        JsArr.Set(a, o + 1, g);
        JsArr.Set(a, o + 2, b);
        return a;
    }
    public IList<float> toArray(IList<float> a, int o = 0)
    {
        JsArr.Set(a, o, r);
        JsArr.Set(a, o + 1, g);
        JsArr.Set(a, o + 2, b);
        return a;
    }
    public TypedArray toArray(TypedArray a, int o = 0)
    {
        a[o] = r;
        a[o + 1] = g;
        a[o + 2] = b;
        return a;
    }
    public Color fromBufferAttribute(BufferAttribute attr, int i)
    {
        r = attr.getX(i);
        g = attr.getY(i);
        b = attr.getZ(i);
        return this;
    }
    public IEnumerator<double> GetEnumerator()
    {
        yield return r;
        yield return g;
        yield return b;
    }
    public override string ToString() => $"Color({JsMath.NumberToString(r)}, {JsMath.NumberToString(g)}, {JsMath.NumberToString(b)})";

    /// <summary>Engine bridge: linear RGB floats.</summary>
    public System.Numerics.Vector3 ToNumerics() => new((float)r, (float)g, (float)b);

    private static readonly Color _color = new();
    private static readonly HSL _hslA = new(), _hslB = new();

    public static readonly IReadOnlyDictionary<string, int> NAMES = new Dictionary<string, int>
    {
        ["aliceblue"] = 0xF0F8FF,
        ["antiquewhite"] = 0xFAEBD7,
        ["aqua"] = 0x00FFFF,
        ["aquamarine"] = 0x7FFFD4,
        ["azure"] = 0xF0FFFF,
        ["beige"] = 0xF5F5DC,
        ["bisque"] = 0xFFE4C4,
        ["black"] = 0x000000,
        ["blanchedalmond"] = 0xFFEBCD,
        ["blue"] = 0x0000FF,
        ["blueviolet"] = 0x8A2BE2,
        ["brown"] = 0xA52A2A,
        ["burlywood"] = 0xDEB887,
        ["cadetblue"] = 0x5F9EA0,
        ["chartreuse"] = 0x7FFF00,
        ["chocolate"] = 0xD2691E,
        ["coral"] = 0xFF7F50,
        ["cornflowerblue"] = 0x6495ED,
        ["cornsilk"] = 0xFFF8DC,
        ["crimson"] = 0xDC143C,
        ["cyan"] = 0x00FFFF,
        ["darkblue"] = 0x00008B,
        ["darkcyan"] = 0x008B8B,
        ["darkgoldenrod"] = 0xB8860B,
        ["darkgray"] = 0xA9A9A9,
        ["darkgreen"] = 0x006400,
        ["darkgrey"] = 0xA9A9A9,
        ["darkkhaki"] = 0xBDB76B,
        ["darkmagenta"] = 0x8B008B,
        ["darkolivegreen"] = 0x556B2F,
        ["darkorange"] = 0xFF8C00,
        ["darkorchid"] = 0x9932CC,
        ["darkred"] = 0x8B0000,
        ["darksalmon"] = 0xE9967A,
        ["darkseagreen"] = 0x8FBC8F,
        ["darkslateblue"] = 0x483D8B,
        ["darkslategray"] = 0x2F4F4F,
        ["darkslategrey"] = 0x2F4F4F,
        ["darkturquoise"] = 0x00CED1,
        ["darkviolet"] = 0x9400D3,
        ["deeppink"] = 0xFF1493,
        ["deepskyblue"] = 0x00BFFF,
        ["dimgray"] = 0x696969,
        ["dimgrey"] = 0x696969,
        ["dodgerblue"] = 0x1E90FF,
        ["firebrick"] = 0xB22222,
        ["floralwhite"] = 0xFFFAF0,
        ["forestgreen"] = 0x228B22,
        ["fuchsia"] = 0xFF00FF,
        ["gainsboro"] = 0xDCDCDC,
        ["ghostwhite"] = 0xF8F8FF,
        ["gold"] = 0xFFD700,
        ["goldenrod"] = 0xDAA520,
        ["gray"] = 0x808080,
        ["green"] = 0x008000,
        ["greenyellow"] = 0xADFF2F,
        ["grey"] = 0x808080,
        ["honeydew"] = 0xF0FFF0,
        ["hotpink"] = 0xFF69B4,
        ["indianred"] = 0xCD5C5C,
        ["indigo"] = 0x4B0082,
        ["ivory"] = 0xFFFFF0,
        ["khaki"] = 0xF0E68C,
        ["lavender"] = 0xE6E6FA,
        ["lavenderblush"] = 0xFFF0F5,
        ["lawngreen"] = 0x7CFC00,
        ["lemonchiffon"] = 0xFFFACD,
        ["lightblue"] = 0xADD8E6,
        ["lightcoral"] = 0xF08080,
        ["lightcyan"] = 0xE0FFFF,
        ["lightgoldenrodyellow"] = 0xFAFAD2,
        ["lightgray"] = 0xD3D3D3,
        ["lightgreen"] = 0x90EE90,
        ["lightgrey"] = 0xD3D3D3,
        ["lightpink"] = 0xFFB6C1,
        ["lightsalmon"] = 0xFFA07A,
        ["lightseagreen"] = 0x20B2AA,
        ["lightskyblue"] = 0x87CEFA,
        ["lightslategray"] = 0x778899,
        ["lightslategrey"] = 0x778899,
        ["lightsteelblue"] = 0xB0C4DE,
        ["lightyellow"] = 0xFFFFE0,
        ["lime"] = 0x00FF00,
        ["limegreen"] = 0x32CD32,
        ["linen"] = 0xFAF0E6,
        ["magenta"] = 0xFF00FF,
        ["maroon"] = 0x800000,
        ["mediumaquamarine"] = 0x66CDAA,
        ["mediumblue"] = 0x0000CD,
        ["mediumorchid"] = 0xBA55D3,
        ["mediumpurple"] = 0x9370DB,
        ["mediumseagreen"] = 0x3CB371,
        ["mediumslateblue"] = 0x7B68EE,
        ["mediumspringgreen"] = 0x00FA9A,
        ["mediumturquoise"] = 0x48D1CC,
        ["mediumvioletred"] = 0xC71585,
        ["midnightblue"] = 0x191970,
        ["mintcream"] = 0xF5FFFA,
        ["mistyrose"] = 0xFFE4E1,
        ["moccasin"] = 0xFFE4B5,
        ["navajowhite"] = 0xFFDEAD,
        ["navy"] = 0x000080,
        ["oldlace"] = 0xFDF5E6,
        ["olive"] = 0x808000,
        ["olivedrab"] = 0x6B8E23,
        ["orange"] = 0xFFA500,
        ["orangered"] = 0xFF4500,
        ["orchid"] = 0xDA70D6,
        ["palegoldenrod"] = 0xEEE8AA,
        ["palegreen"] = 0x98FB98,
        ["paleturquoise"] = 0xAFEEEE,
        ["palevioletred"] = 0xDB7093,
        ["papayawhip"] = 0xFFEFD5,
        ["peachpuff"] = 0xFFDAB9,
        ["peru"] = 0xCD853F,
        ["pink"] = 0xFFC0CB,
        ["plum"] = 0xDDA0DD,
        ["powderblue"] = 0xB0E0E6,
        ["purple"] = 0x800080,
        ["rebeccapurple"] = 0x663399,
        ["red"] = 0xFF0000,
        ["rosybrown"] = 0xBC8F8F,
        ["royalblue"] = 0x4169E1,
        ["saddlebrown"] = 0x8B4513,
        ["salmon"] = 0xFA8072,
        ["sandybrown"] = 0xF4A460,
        ["seagreen"] = 0x2E8B57,
        ["seashell"] = 0xFFF5EE,
        ["sienna"] = 0xA0522D,
        ["silver"] = 0xC0C0C0,
        ["skyblue"] = 0x87CEEB,
        ["slateblue"] = 0x6A5ACD,
        ["slategray"] = 0x708090,
        ["slategrey"] = 0x708090,
        ["snow"] = 0xFFFAFA,
        ["springgreen"] = 0x00FF7F,
        ["steelblue"] = 0x4682B4,
        ["tan"] = 0xD2B48C,
        ["teal"] = 0x008080,
        ["thistle"] = 0xD8BFD8,
        ["tomato"] = 0xFF6347,
        ["turquoise"] = 0x40E0D0,
        ["violet"] = 0xEE82EE,
        ["wheat"] = 0xF5DEB3,
        ["white"] = 0xFFFFFF,
        ["whitesmoke"] = 0xF5F5F5,
        ["yellow"] = 0xFFFF00,
        ["yellowgreen"] = 0x9ACD32,
    };
}

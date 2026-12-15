using System.Globalization;

namespace BdvEngine.CanvasRaster;

/// <summary>One CSS filter function of <c>ctx.filter</c>, applied to the shape's layer before compositing.</summary>
internal sealed class FilterOp
{
    public string Name = "";
    public double A;                 // amount / sigma / angle
    public double Dx, Dy, Sigma;     // drop-shadow
    public CssColor Color = CssColor.Black;

    /// <summary>Parse a filter list; "none" → empty; invalid → null (the assignment is ignored).</summary>
    public static List<FilterOp>? ParseList(string s)
    {
        var list = new List<FilterOp>();
        s = s.Trim();
        if (s.Length == 0 || s == "none")
            return list;
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
                i++;
            if (i >= s.Length)
                break;
            int p = s.IndexOf('(', i);
            if (p < 0)
                return null;
            string name = s[i..p].Trim().ToLowerInvariant();
            int depth = 0, j = p;
            for (; j < s.Length; j++)
            {
                if (s[j] == '(')
                    depth++;
                else if (s[j] == ')' && --depth == 0)
                    break;
            }
            if (j >= s.Length)
                return null;
            string arg = s.Substring(p + 1, j - p - 1).Trim();
            var op = new FilterOp { Name = name };
            switch (name)
            {
                case "blur":
                    if (arg.Length == 0)
                        op.A = 0;
                    else if (!Length(arg, out op.A) || op.A < 0)
                        return null;
                    break;
                case "brightness":
                case "contrast":
                case "grayscale":
                case "sepia":
                case "saturate":
                case "invert":
                case "opacity":
                    if (arg.Length == 0)
                        op.A = 1;
                    else if (!Amount(arg, out op.A) || op.A < 0)
                        return null;
                    if (name is "grayscale" or "sepia" or "invert" or "opacity")
                        op.A = Math.Min(op.A, 1);
                    break;
                case "hue-rotate":
                    if (arg.Length == 0)
                        op.A = 0;
                    else if (!Angle(arg, out op.A))
                        return null;
                    break;
                case "drop-shadow":
                    {
                        // <color>? <dx> <dy> <blur>? <color>?
                        var parts = SplitTop(arg);
                        var lens = new List<double>();
                        foreach (var part in parts)
                        {
                            if (Length(part, out var v))
                                lens.Add(v);
                            else if (CssColor.TryParse(part, out var c))
                                op.Color = c;
                            else
                                return null;
                        }
                        if (lens.Count < 2 || lens.Count > 3)
                            return null;
                        op.Dx = lens[0];
                        op.Dy = lens[1];
                        op.Sigma = lens.Count > 2 ? lens[2] / 2 : 0;
                        break;
                    }
                default:
                    return null;
            }
            list.Add(op);
            i = j + 1;
        }
        return list;
    }

    private static List<string> SplitTop(string s)
    {
        var r = new List<string>();
        int depth = 0, start = 0;
        for (int i = 0; i <= s.Length; i++)
        {
            if (i == s.Length || (depth == 0 && char.IsWhiteSpace(s[i])))
            {
                if (i > start)
                    r.Add(s[start..i]);
                start = i + 1;
                continue;
            }
            if (s[i] == '(')
                depth++;
            else if (s[i] == ')')
                depth--;
        }
        return r;
    }

    private static bool Length(string s, out double v)
    {
        s = s.Trim().ToLowerInvariant();
        double mul = 1;
        if (s.EndsWith("px"))
            s = s[..^2];
        else if (s.EndsWith("em"))
        {
            s = s[..^2];
            mul = 16;
        }
        else if (s != "0" && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            v = 0;
            return false;
        }
        bool ok = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        v *= mul;
        return ok;
    }

    private static bool Amount(string s, out double v)
    {
        s = s.Trim();
        bool pct = s.EndsWith('%');
        if (pct)
            s = s[..^1];
        bool ok = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        if (pct)
            v /= 100;
        return ok;
    }

    private static bool Angle(string s, out double deg)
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
        bool ok = double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out deg);
        deg *= mul;
        return ok;
    }

    public static double Reach(List<FilterOp> list)
    {
        double r = 0;
        foreach (var f in list)
        {
            if (f.Name == "blur")
                r += f.A * 3 + 2;
            else if (f.Name == "drop-shadow")
                r += Math.Max(Math.Abs(f.Dx), Math.Abs(f.Dy)) + f.Sigma * 3 + 2;
        }
        return r;
    }

    /// <summary>Apply the filter chain to a premultiplied layer in place.</summary>
    public static void Apply(List<FilterOp> list, Surface layer, Canvas2D canvas)
    {
        // [perf-canvas] Chrome's software canvas blurs through Skia's blur image filter (three boxes at every σ, none below
        // σ ≈ 0.8); its GPU canvas (GpuBlend) with a Gaussian kernel — kept as before
        bool skiaCpu = !canvas.GpuBlend;
        foreach (var f in list)
        {
            switch (f.Name)
            {
                case "blur":
                    if (f.A > 0)
                    {
                        if (skiaCpu)
                            Blur.BlurImageFilterInPlace(layer.Px, layer.W, layer.H, 4, f.A, f.A);
                        else
                            Blur.BlurInPlace(layer.Px, layer.W, layer.H, 4, f.A, f.A);
                    }
                    break;
                case "drop-shadow":
                    {
                        var sh = new Surface(layer.W, layer.H);
                        int dx = (int)Math.Round(f.Dx), dy = (int)Math.Round(f.Dy);
                        for (int y = 0; y < layer.H; y++)
                        {
                            int sy = y - dy;
                            if (sy < 0 || sy >= layer.H)
                                continue;
                            for (int x = 0; x < layer.W; x++)
                            {
                                int sx = x - dx;
                                if (sx < 0 || sx >= layer.W)
                                    continue;
                                sh.Px[(y * layer.W + x) * 4 + 3] = layer.Px[(sy * layer.W + sx) * 4 + 3];
                            }
                        }
                        Canvas2D.ApplyShadow(sh, f.Color, f.Sigma, imageFilter: skiaCpu);
                        // layer over shadow
                        var t = Blend.ByteToFloat;
                        for (int i = 0; i < layer.W * layer.H; i++)
                        {
                            int o = i * 4;
                            float sa = t[layer.Px[o + 3]];
                            for (int c = 0; c < 4; c++)
                                layer.Px[o + c] = Blend.ToByte(t[layer.Px[o + c]] + t[sh.Px[o + c]] * (1 - sa));
                        }
                        break;
                    }
                default:
                    ColorMatrix(f, layer);
                    break;
            }
        }
    }

    private static void ColorMatrix(FilterOp f, Surface layer)
    {
        // 4×5 matrix on unpremultiplied colour (CSS filter-effects definitions)
        float[] m = Matrix(f);
        var px = layer.Px;
        int n = layer.W * layer.H;
        var t = Blend.ByteToFloat;
        for (int i = 0; i < n; i++)
        {
            int o = i * 4;
            int a8 = px[o + 3];
            if (a8 == 0 && f.Name != "opacity")
                continue;
            float a = t[a8];
            float r = a > 0 ? t[px[o]] / a : 0, g = a > 0 ? t[px[o + 1]] / a : 0, b = a > 0 ? t[px[o + 2]] / a : 0;
            float nr = m[0] * r + m[1] * g + m[2] * b + m[3] * a + m[4];
            float ng = m[5] * r + m[6] * g + m[7] * b + m[8] * a + m[9];
            float nb = m[10] * r + m[11] * g + m[12] * b + m[13] * a + m[14];
            float na = m[15] * r + m[16] * g + m[17] * b + m[18] * a + m[19];
            nr = Math.Clamp(nr, 0, 1);
            ng = Math.Clamp(ng, 0, 1);
            nb = Math.Clamp(nb, 0, 1);
            na = Math.Clamp(na, 0, 1);
            px[o] = Blend.ToByte(nr * na);
            px[o + 1] = Blend.ToByte(ng * na);
            px[o + 2] = Blend.ToByte(nb * na);
            px[o + 3] = Blend.ToByte(na);
        }
    }

    private static float[] Matrix(FilterOp f)
    {
        float a = (float)f.A;
        switch (f.Name)
        {
            case "brightness":
                return new[] { a, 0, 0, 0, 0, 0, a, 0, 0, 0, 0, 0, a, 0, 0, 0, 0, 0, 1, 0f };
            case "contrast":
                {
                    float c = 0.5f - 0.5f * a;
                    return new[] { a, 0, 0, 0, c, 0, a, 0, 0, c, 0, 0, a, 0, c, 0, 0, 0, 1, 0f };
                }
            case "opacity":
                return new[] { 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, a, 0f };
            case "invert":
                {
                    float k = 1 - 2 * a;
                    return new[] { k, 0, 0, 0, a, 0, k, 0, 0, a, 0, 0, k, 0, a, 0, 0, 0, 1, 0f };
                }
            case "grayscale":
                {
                    float s = 1 - a;
                    return new[] { 0.2126f + 0.7874f * s, 0.7152f - 0.7152f * s, 0.0722f - 0.0722f * s, 0, 0,
                               0.2126f - 0.2126f * s, 0.7152f + 0.2848f * s, 0.0722f - 0.0722f * s, 0, 0,
                               0.2126f - 0.2126f * s, 0.7152f - 0.7152f * s, 0.0722f + 0.9278f * s, 0, 0, 0, 0, 0, 1, 0 };
                }
            case "sepia":
                {
                    float s = 1 - a;
                    return new[] { 0.393f + 0.607f * s, 0.769f - 0.769f * s, 0.189f - 0.189f * s, 0, 0,
                               0.349f - 0.349f * s, 0.686f + 0.314f * s, 0.168f - 0.168f * s, 0, 0,
                               0.272f - 0.272f * s, 0.534f - 0.534f * s, 0.131f + 0.869f * s, 0, 0, 0, 0, 0, 1, 0 };
                }
            case "saturate":
                return new[] { 0.213f + 0.787f * a, 0.715f - 0.715f * a, 0.072f - 0.072f * a, 0, 0,
                               0.213f - 0.213f * a, 0.715f + 0.285f * a, 0.072f - 0.072f * a, 0, 0,
                               0.213f - 0.213f * a, 0.715f - 0.715f * a, 0.072f + 0.928f * a, 0, 0, 0, 0, 0, 1, 0 };
            case "hue-rotate":
                {
                    double rad = f.A * Math.PI / 180;
                    float c = (float)Math.Cos(rad), s = (float)Math.Sin(rad);
                    return new[] { 0.213f + c * 0.787f - s * 0.213f, 0.715f - c * 0.715f - s * 0.715f, 0.072f - c * 0.072f + s * 0.928f, 0, 0,
                               0.213f - c * 0.213f + s * 0.143f, 0.715f + c * 0.285f + s * 0.140f, 0.072f - c * 0.072f - s * 0.283f, 0, 0,
                               0.213f - c * 0.213f - s * 0.787f, 0.715f - c * 0.715f + s * 0.715f, 0.072f + c * 0.928f + s * 0.072f, 0, 0, 0, 0, 0, 1, 0 };
                }
        }
        return new[] { 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0f };
    }
}

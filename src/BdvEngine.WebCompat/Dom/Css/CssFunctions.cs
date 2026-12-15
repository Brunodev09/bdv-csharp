namespace BdvEngine.Dom.Css;

/// <summary>transform functions: computed values and matrices.</summary>
internal static class Transforms
{
    public static TfFn? Compute(TfSpec sp, UnitCtx u)
    {
        var a = sp.Args;
        float Num(int i, float def = 0) => i < a.Length && Calc.ToNumber(a[i], u, allowPercent: true) is double d ? (float)d : def;
        float Deg(int i) => i < a.Length && Calc.ToAngle(a[i], u) is double d ? (float)d : float.NaN;
        Len L(int i) => i < a.Length ? Calc.ToLen(a[i], u) : Len.Zero;
        switch (sp.Kind)
        {
            case TfKind.Matrix:
                if (a.Length != 6)
                    return null;
                return new TfFn(TfKind.Matrix, Num(0), Num(1), Num(2), Num(3), Num(4), Num(5));
            case TfKind.Translate:
            case TfKind.Translate3d:
                {
                    if (a.Length is < 1 or > 3)
                        return null;
                    var x = L(0);
                    var y = a.Length > 1 ? L(1) : Len.Zero;
                    if (!x.IsLength || !y.IsLength)
                        return null;
                    return new TfFn(TfKind.Translate, lx: x, ly: y);
                }
            case TfKind.TranslateX:
                {
                    var x = L(0);
                    if (!x.IsLength)
                        return null;
                    return new TfFn(TfKind.Translate, lx: x, ly: Len.Zero);
                }
            case TfKind.TranslateY:
                {
                    var y = L(0);
                    if (!y.IsLength)
                        return null;
                    return new TfFn(TfKind.Translate, lx: Len.Zero, ly: y);
                }
            case TfKind.TranslateZ:
                return new TfFn(TfKind.Translate, lx: Len.Zero, ly: Len.Zero);
            case TfKind.Scale:
            case TfKind.Scale3d:
                if (a.Length is < 1 or > 3)
                    return null;
                return new TfFn(TfKind.Scale, Num(0, 1), a.Length > 1 ? Num(1, 1) : Num(0, 1));
            case TfKind.ScaleX:
                return new TfFn(TfKind.Scale, Num(0, 1), 1);
            case TfKind.ScaleY:
                return new TfFn(TfKind.Scale, 1, Num(0, 1));
            case TfKind.ScaleZ:
                return new TfFn(TfKind.Scale, 1, 1);
            case TfKind.Rotate:
            case TfKind.RotateZ:
                {
                    float d = Deg(0);
                    if (float.IsNaN(d))
                        return null;
                    return new TfFn(TfKind.Rotate, d);
                }
            case TfKind.Rotate3d:
                {
                    // only rotations about the z axis are 2D
                    if (a.Length != 4)
                        return null;
                    float z = Num(2), d = Deg(3);
                    if (float.IsNaN(d))
                        return null;
                    return new TfFn(TfKind.Rotate, z < 0 ? -d : d);
                }
            case TfKind.RotateX:
            case TfKind.RotateY:
                {
                    // a flat projection: rotateY(180deg) mirrors; others scale by cos
                    float d = Deg(0);
                    if (float.IsNaN(d))
                        return null;
                    float c = MathF.Cos(d * MathF.PI / 180);
                    return sp.Kind == TfKind.RotateX ? new TfFn(TfKind.Scale, 1, c) : new TfFn(TfKind.Scale, c, 1);
                }
            case TfKind.Skew:
                {
                    float x = Deg(0), y = a.Length > 1 ? Deg(1) : 0;
                    if (float.IsNaN(x) || float.IsNaN(y))
                        return null;
                    return new TfFn(TfKind.Skew, x, y);
                }
            case TfKind.SkewX:
                {
                    float x = Deg(0);
                    if (float.IsNaN(x))
                        return null;
                    return new TfFn(TfKind.Skew, x, 0);
                }
            case TfKind.SkewY:
                {
                    float y = Deg(0);
                    if (float.IsNaN(y))
                        return null;
                    return new TfFn(TfKind.Skew, 0, y);
                }
            case TfKind.Perspective:
                return new TfFn(TfKind.Scale, 1, 1);
            case TfKind.Matrix3d:
                if (a.Length != 16)
                    return null;
                return new TfFn(TfKind.Matrix, Num(0), Num(1), Num(4), Num(5), Num(12), Num(13));
        }
        return null;
    }

    /// <summary>The individual <c>translate</c> / <c>rotate</c> / <c>scale</c> properties.</summary>
    public static TfFn? ComputeIndividual(P id, List<Token> t, List<(int s, int e)> cv, in UnitCtx u)
    {
        var nodes = new List<CNode>();
        foreach (var (s, e) in cv)
        {
            if (t[s].Type == Tk.Ident && id == P.Rotate && t[s].Text.ToLowerInvariant() is "x" or "y" or "z")
                continue;
            var n = Calc.Parse(t, s, e);
            if (n == null)
                return null;
            nodes.Add(n);
        }
        if (nodes.Count == 0)
            return null;
        switch (id)
        {
            case P.Translate:
                {
                    var x = Calc.ToLen(nodes[0], u);
                    var y = nodes.Count > 1 ? Calc.ToLen(nodes[1], u) : Len.Zero;
                    if (!x.IsLength || !y.IsLength)
                        return null;
                    return new TfFn(TfKind.Translate, lx: x, ly: y);
                }
            case P.Rotate:
                {
                    var d = Calc.ToAngle(nodes[^1], u);
                    return d is double dd ? new TfFn(TfKind.Rotate, (float)dd) : null;
                }
            default:
                {
                    var sx = Calc.ToNumber(nodes[0], u, allowPercent: true);
                    var sy = nodes.Count > 1 ? Calc.ToNumber(nodes[1], u, allowPercent: true) : sx;
                    if (sx == null || sy == null)
                        return null;
                    return new TfFn(TfKind.Scale, (float)sx, (float)sy);
                }
        }
    }

    /// <summary>The element's transform as a 2×3 matrix in its own border-box space (origin applied):
    /// device = M · local. Returns false for the identity.</summary>
    public static bool Matrix(ComputedStyle cs, float w, float h, out Affine2 m)
    {
        m = Affine2.Identity;
        if (!cs.HasTransform)
            return false;
        float ox = cs.TransformOriginX.Resolve(w), oy = cs.TransformOriginY.Resolve(h);
        var acc = Affine2.Translation(ox, oy);
        foreach (var f in cs.IndividualTransforms)
            acc = acc * FnMatrix(f, w, h);
        foreach (var f in cs.Transform)
            acc = acc * FnMatrix(f, w, h);
        acc = acc * Affine2.Translation(-ox, -oy);
        m = acc;
        return true;
    }

    public static Affine2 FnMatrix(in TfFn f, float w, float h)
    {
        switch (f.Kind)
        {
            case TfKind.Matrix:
                return new Affine2(f.A, f.B, f.C, f.D, f.E, f.F);
            case TfKind.Translate:
                return Affine2.Translation(f.LX.Resolve(w), f.LY.Resolve(h));
            case TfKind.Scale:
                return new Affine2(f.A, 0, 0, f.B, 0, 0);
            case TfKind.Rotate:
                {
                    double r = f.A * Math.PI / 180;
                    float c = (float)Math.Cos(r), s = (float)Math.Sin(r);
                    // exact quarter turns (no float noise → crisp edges)
                    if (Math.Abs(f.A % 90) < 1e-6)
                    {
                        c = MathF.Round(c);
                        s = MathF.Round(s);
                    }
                    return new Affine2(c, s, -s, c, 0, 0);
                }
            case TfKind.Skew:
                return new Affine2(1, MathF.Tan(f.B * MathF.PI / 180), MathF.Tan(f.A * MathF.PI / 180), 1, 0, 0);
        }
        return Affine2.Identity;
    }
}

/// <summary>2D affine matrix (CSS / canvas order): x' = A·x + C·y + E, y' = B·x + D·y + F.</summary>
internal readonly struct Affine2
{
    public readonly float A, B, C, D, E, F;
    public Affine2(float a, float b, float c, float d, float e, float f)
    {
        A = a;
        B = b;
        C = c;
        D = d;
        E = e;
        F = f;
    }
    public static readonly Affine2 Identity = new(1, 0, 0, 1, 0, 0);
    public static Affine2 Translation(float x, float y) => new(1, 0, 0, 1, x, y);
    public static Affine2 Scaling(float s) => new(s, 0, 0, s, 0, 0);
    public bool IsIdentity => A == 1 && B == 0 && C == 0 && D == 1 && E == 0 && F == 0;
    public bool IsTranslation => A == 1 && B == 0 && C == 0 && D == 1;
    public bool IsAxisAligned => B == 0 && C == 0;
    public float ScaleX => MathF.Sqrt(A * A + B * B);
    public float ScaleY => MathF.Sqrt(C * C + D * D);
    public float Det => A * D - B * C;

    public static Affine2 operator *(in Affine2 m, in Affine2 n) => new(
        m.A * n.A + m.C * n.B, m.B * n.A + m.D * n.B,
        m.A * n.C + m.C * n.D, m.B * n.C + m.D * n.D,
        m.A * n.E + m.C * n.F + m.E, m.B * n.E + m.D * n.F + m.F);

    public (float x, float y) Map(float x, float y) => (A * x + C * y + E, B * x + D * y + F);

    public Affine2 Invert()
    {
        float det = Det;
        if (MathF.Abs(det) < 1e-12f)
            return Identity;
        float id = 1 / det;
        return new Affine2(D * id, -B * id, -C * id, A * id, (C * F - D * E) * id, (B * E - A * F) * id);
    }

    public Affine2 Translated(float x, float y) => this * Translation(x, y);

    /// <summary>Axis-aligned bounds of a rect mapped by this matrix.</summary>
    public (float x0, float y0, float x1, float y1) MapRect(float x, float y, float w, float h)
    {
        var (ax, ay) = Map(x, y);
        var (bx, by) = Map(x + w, y);
        var (cx, cy) = Map(x, y + h);
        var (dx, dy) = Map(x + w, y + h);
        return (MathF.Min(MathF.Min(ax, bx), MathF.Min(cx, dx)), MathF.Min(MathF.Min(ay, by), MathF.Min(cy, dy)),
                MathF.Max(MathF.Max(ax, bx), MathF.Max(cx, dx)), MathF.Max(MathF.Max(ay, by), MathF.Max(cy, dy)));
    }

    public override string ToString() => $"matrix({Len.Fmt(A)}, {Len.Fmt(B)}, {Len.Fmt(C)}, {Len.Fmt(D)}, {Len.Fmt(E)}, {Len.Fmt(F)})";
}

internal static class Filters
{
    public static FilterFn[]? Parse(List<Token> t, List<(int s, int e)> cv, UnitCtx u)
    {
        var list = new List<FilterFn>();
        foreach (var (s, e) in cv)
        {
            var tk = t[s];
            // [dom-filter] url(#id) / url("#id"): an SVG <filter> reference (Paint/FilterChain resolves and runs it)
            if (tk.Type == Tk.Url)
            {
                list.Add(new FilterFn(FilterKind.Url, 0, default, tk.Text.Trim()));
                continue;
            }
            if (tk.Type == Tk.Function && tk.Text == "url")
            {
                string? href = null;
                for (int i = s + 1; i < e; i++)
                if (t[i].Type == Tk.String)
                {
                    href = t[i].Text;
                    break;
                }
                if (href == null)
                    return null;
                list.Add(new FilterFn(FilterKind.Url, 0, default, href.Trim()));
                continue;
            }
            if (tk.Type != Tk.Function)
                return null;
            var args = Shorthand.Components(t, s + 1, e - 1);
            float Amt(float def)
            {
                if (args.Count == 0)
                    return def;
                var n = Calc.Parse(t, args[0].s, args[0].e);
                if (n == null)
                    return float.NaN;
                return Calc.ToNumber(n, u, allowPercent: true) is double d ? (float)d : float.NaN;
            }
            FilterFn f;
            switch (tk.Text)
            {
                case "blur":
                    {
                        float px = 0;
                        if (args.Count > 0 && Calc.Parse(t, args[0].s, args[0].e) is { } bn)
                        {
                            var l = Calc.ToLen(bn, u);
                            if (l.Unit != LU.Px)
                                return null;
                            px = l.Px;
                        }
                        f = new FilterFn(FilterKind.Blur, px);
                        break;
                    }
                case "brightness":
                    f = new FilterFn(FilterKind.Brightness, Amt(1));
                    break;
                case "contrast":
                    f = new FilterFn(FilterKind.Contrast, Amt(1));
                    break;
                case "grayscale":
                    f = new FilterFn(FilterKind.Grayscale, Math.Min(1, Amt(1)));
                    break;
                case "invert":
                    f = new FilterFn(FilterKind.Invert, Math.Min(1, Amt(1)));
                    break;
                case "opacity":
                    f = new FilterFn(FilterKind.Opacity, Math.Min(1, Amt(1)));
                    break;
                case "saturate":
                    f = new FilterFn(FilterKind.Saturate, Amt(1));
                    break;
                case "sepia":
                    f = new FilterFn(FilterKind.Sepia, Math.Min(1, Amt(1)));
                    break;
                case "hue-rotate":
                    {
                        float d = 0;
                        if (args.Count > 0 && Calc.Parse(t, args[0].s, args[0].e) is { } hn && Calc.ToAngle(hn, u) is double dd)
                            d = (float)dd;
                        f = new FilterFn(FilterKind.HueRotate, d);
                        break;
                    }
                case "drop-shadow":
                    {
                        var sh = ShadowParser.Parse(t, s + 1, e - 1, text: true);
                        if (sh == null || sh.Count != 1)
                            return null;
                        var (lens, col, _) = sh[0];
                        float L(int k) => k < lens.Length ? Calc.ToLen(lens[k], u).Resolve(0) : 0;
                        f = new FilterFn(FilterKind.DropShadow, 0, new Shadow(L(0), L(1), L(2), 0, col, false));
                        break;
                    }
                default:
                    return null;
            }
            if (float.IsNaN(f.Amount) || f.Amount < 0)
                return null;
            list.Add(f);
        }
        return list.ToArray();
    }

    /// <summary>Colour-matrix of the filter list (applied in premultiplied space, exact for linear filters): rows r,g,b,a
    /// of a 4×5 matrix (last column = offset). drop-shadow / blur are handled separately by the painter.</summary>
    public static float[] ColorMatrix(FilterFn[] list)
    {
        var m = Ident();
        foreach (var f in list)
        {
            float[]? k = null;
            float a = f.Amount;
            switch (f.Kind)
            {
                case FilterKind.Brightness:
                    k = new float[] { a, 0, 0, 0, 0, 0, a, 0, 0, 0, 0, 0, a, 0, 0, 0, 0, 0, 1, 0 };
                    break;
                case FilterKind.Contrast:
                    {
                        float o = 0.5f - 0.5f * a;
                        k = new float[] { a, 0, 0, 0, o, 0, a, 0, 0, o, 0, 0, a, 0, o, 0, 0, 0, 1, 0 };
                        break;
                    }
                case FilterKind.Grayscale:
                    {
                        float g = 1 - a;
                        k = new float[]
                        {
                        0.2126f + 0.7874f * g, 0.7152f - 0.7152f * g, 0.0722f - 0.0722f * g, 0, 0,
                        0.2126f - 0.2126f * g, 0.7152f + 0.2848f * g, 0.0722f - 0.0722f * g, 0, 0,
                        0.2126f - 0.2126f * g, 0.7152f - 0.7152f * g, 0.0722f + 0.9278f * g, 0, 0,
                        0, 0, 0, 1, 0,
                        };
                        break;
                    }
                case FilterKind.Sepia:
                    {
                        float g = 1 - a;
                        k = new float[]
                        {
                        0.393f + 0.607f * g, 0.769f - 0.769f * g, 0.189f - 0.189f * g, 0, 0,
                        0.349f - 0.349f * g, 0.686f + 0.314f * g, 0.168f - 0.168f * g, 0, 0,
                        0.272f - 0.272f * g, 0.534f - 0.534f * g, 0.131f + 0.869f * g, 0, 0,
                        0, 0, 0, 1, 0,
                        };
                        break;
                    }
                case FilterKind.Saturate:
                    k = new float[]
                    {
                        0.213f + 0.787f * a, 0.715f - 0.715f * a, 0.072f - 0.072f * a, 0, 0,
                        0.213f - 0.213f * a, 0.715f + 0.285f * a, 0.072f - 0.072f * a, 0, 0,
                        0.213f - 0.213f * a, 0.715f - 0.715f * a, 0.072f + 0.928f * a, 0, 0,
                        0, 0, 0, 1, 0,
                    };
                    break;
                case FilterKind.HueRotate:
                    {
                        float r = a * MathF.PI / 180, c = MathF.Cos(r), s = MathF.Sin(r);
                        k = new float[]
                        {
                        0.213f + c * 0.787f - s * 0.213f, 0.715f - c * 0.715f - s * 0.715f, 0.072f - c * 0.072f + s * 0.928f, 0, 0,
                        0.213f - c * 0.213f + s * 0.143f, 0.715f + c * 0.285f + s * 0.140f, 0.072f - c * 0.072f - s * 0.283f, 0, 0,
                        0.213f - c * 0.213f - s * 0.787f, 0.715f - c * 0.715f + s * 0.715f, 0.072f + c * 0.928f + s * 0.072f, 0, 0,
                        0, 0, 0, 1, 0,
                        };
                        break;
                    }
                case FilterKind.Invert:
                    k = new float[] { 1 - 2 * a, 0, 0, 0, a, 0, 1 - 2 * a, 0, 0, a, 0, 0, 1 - 2 * a, 0, a, 0, 0, 0, 1, 0 };
                    break;
                case FilterKind.Opacity:
                    k = new float[] { 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, a, 0 };
                    break;
            }
            if (k != null)
                m = Mul(k, m);
        }
        return m;
    }

    public static bool HasColorFilter(FilterFn[] list)
    {
        foreach (var f in list)
        if (f.Kind is not (FilterKind.Blur or FilterKind.DropShadow or FilterKind.Url))
            return true;
        return false;
    }

    /// <summary>[dom-filter] Does the list reference an SVG filter (the whole list then runs on the element's layer, in order)?</summary>
    public static bool HasUrl(FilterFn[] list)
    {
        foreach (var f in list)
        if (f.Kind == FilterKind.Url)
            return true;
        return false;
    }

    private static float[] Ident() => new float[] { 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0 };

    // (a ∘ b): apply b first, then a
    internal static float[] Mul(float[] a, float[] b)
    {
        var r = new float[20];
        for (int i = 0; i < 4; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                float s = 0;
                for (int k = 0; k < 4; k++)
                    s += a[i * 5 + k] * b[k * 5 + j];
                r[i * 5 + j] = s;
            }
            float o = a[i * 5 + 4];
            for (int k = 0; k < 4; k++)
                o += a[i * 5 + k] * b[k * 5 + 4];
            r[i * 5 + 4] = o;
        }
        return r;
    }
}

internal static class ClipPaths
{
    public static ClipShape? Parse(List<Token> t, List<(int s, int e)> cv, in UnitCtx u)
    {
        var (s, e) = cv[0];
        var tk = t[s];
        // [dom-filter] url(#id): an SVG <clipPath> (Paint/SvgClipMask.cs renders it as the clip mask)
        if (tk.Type == Tk.Url)
            return new ClipShape { Kind = "url", Url = tk.Text.Trim() };
        if (tk.Type == Tk.Function && tk.Text == "url")
        {
            for (int i = s + 1; i < e; i++)
            if (t[i].Type == Tk.String)
                return new ClipShape { Kind = "url", Url = t[i].Text.Trim() };
            return null;
        }
        if (tk.Type != Tk.Function)
            return null;
        var c = new ClipShape { Kind = tk.Text };
        switch (tk.Text)
        {
            case "polygon":
                {
                    var parts = TokenStream.SplitCommas(t, s + 1, e - 1);
                    int first = 0;
                    var p0 = Shorthand.Components(t, parts[0].s, parts[0].e);
                    if (p0.Count == 1 && t[p0[0].s].Type == Tk.Ident)
                    {
                        c.EvenOdd = t[p0[0].s].IsIdent("evenodd");
                        first = 1;
                    }
                    for (int i = first; i < parts.Count; i++)
                    {
                        var pc = Shorthand.Components(t, parts[i].s, parts[i].e);
                        if (pc.Count != 2)
                            return null;
                        var x = Calc.Parse(t, pc[0].s, pc[0].e);
                        var y = Calc.Parse(t, pc[1].s, pc[1].e);
                        if (x == null || y == null)
                            return null;
                        c.Points.Add((Calc.ToLen(x, u), Calc.ToLen(y, u)));
                    }
                    return c.Points.Count >= 3 ? c : null;
                }
            case "inset":
                {
                    var ic = Shorthand.Components(t, s + 1, e - 1);
                    var lens = new List<Len>();
                    foreach (var (a, b) in ic)
                    {
                        if (t[a].IsIdent("round"))
                            break;
                        var n = Calc.Parse(t, a, b);
                        if (n == null)
                            return null;
                        lens.Add(Calc.ToLen(n, u));
                    }
                    if (lens.Count is < 1 or > 4)
                        return null;
                    c.Insets = new[] { lens[0], lens.Count > 1 ? lens[1] : lens[0], lens.Count > 2 ? lens[2] : lens[0], lens.Count > 3 ? lens[3] : (lens.Count > 1 ? lens[1] : lens[0]) };
                    return c;
                }
            case "circle":
            case "ellipse":
                {
                    var ic = Shorthand.Components(t, s + 1, e - 1);
                    int at = ic.FindIndex(x => t[x.s].IsIdent("at"));
                    var radii = at < 0 ? ic : ic.GetRange(0, at);
                    c.Cx = Len.Percent(50);
                    c.Cy = Len.Percent(50);
                    var rs = new List<Len>();
                    foreach (var (a, b) in radii)
                    {
                        if (t[a].Type == Tk.Ident)
                        {
                            c.RadiusKeyword = t[a].Text.ToLowerInvariant();
                            continue;
                        }
                        var n = Calc.Parse(t, a, b);
                        if (n == null)
                            return null;
                        rs.Add(Calc.ToLen(n, u));
                    }
                    if (rs.Count == 0 && c.RadiusKeyword.Length == 0)
                        c.RadiusKeyword = "closest-side";
                    if (rs.Count > 0)
                    {
                        c.Rx = rs[0];
                        c.Ry = rs.Count > 1 ? rs[1] : rs[0];
                    }
                    if (at >= 0)
                    {
                        var pos = Shorthand.PositionXY(t, ic.GetRange(at + 1, ic.Count - at - 1));
                        if (pos == null)
                            return null;
                        var x = ImageParser.PosNode(pos.Value.x);
                        var y = ImageParser.PosNode(pos.Value.y);
                        if (x == null || y == null)
                            return null;
                        c.Cx = Calc.ToLen(x, u);
                        c.Cy = Calc.ToLen(y, u);
                    }
                    return c;
                }
        }
        return null;
    }
}

/// <summary>grid-template-* / grid-auto-* / grid-*-start|end parsing.</summary>
internal static class Grid
{
    public static bool TrackListValue(List<Token> t, in UnitCtx u, out TrackList? list)
    {
        list = null;
        var cv = Shorthand.Components(t, 0, t.Count);
        if (cv.Count == 1 && t[cv[0].s].IsIdent("none"))
            return true;
        var tl = new TrackList();
        bool afterAuto = false;
        foreach (var (s, e) in cv)
        {
            var tk = t[s];
            if (tk.Type == Tk.LBracket)
                continue;   // line names
            if (tk.Type == Tk.Function && tk.Text == "repeat")
            {
                var args = TokenStream.SplitCommas(t, s + 1, e - 1);
                if (args.Count != 2)
                    return false;
                var countTxt = Tokenizer.Serialize(t, args[0].s, args[0].e).ToLowerInvariant();
                var sizes = TrackSizes(t, args[1].s, args[1].e, u);
                if (sizes == null || sizes.Count == 0)
                    return false;
                if (countTxt is "auto-fill" or "auto-fit")
                {
                    if (tl.AutoRepeat != null)
                        return false;
                    tl.AutoRepeat = sizes;
                    tl.AutoFit = countTxt == "auto-fit";
                    afterAuto = true;
                    continue;
                }
                if (!int.TryParse(countTxt, out int count) || count < 1)
                    return false;
                for (int k = 0; k < Math.Min(count, 1000); k++)
                    (afterAuto ? tl.After : tl.Before).AddRange(sizes);
                continue;
            }
            var one = TrackSize1(t, s, e, u);
            if (one == null)
                return false;
            (afterAuto ? tl.After : tl.Before).Add(one);
        }
        list = tl;
        return true;
    }

    public static List<TrackSize>? TrackSizes(List<Token> t, int s, int e, in UnitCtx u)
    {
        var r = new List<TrackSize>();
        foreach (var (a, b) in Shorthand.Components(t, s, e))
        {
            if (t[a].Type == Tk.LBracket)
                continue;
            var ts = TrackSize1(t, a, b, u);
            if (ts == null)
                return null;
            r.Add(ts);
        }
        return r;
    }

    private static TrackSize? TrackSize1(List<Token> t, int s, int e, in UnitCtx u)
    {
        var tk = t[s];
        if (tk.Type == Tk.Dimension && tk.Text == "fr" && e - s == 1)
            return new TrackSize { Kind = TrackKind.Fr, Fr = (float)tk.Num };
        if (tk.Type == Tk.Ident)
            switch (tk.Text.ToLowerInvariant())
            {
                case "auto":
                    return new TrackSize { Kind = TrackKind.Auto };
                case "min-content":
                    return new TrackSize { Kind = TrackKind.MinContent };
                case "max-content":
                    return new TrackSize { Kind = TrackKind.MaxContent };
                default:
                    return null;
            }
        if (tk.Type == Tk.Function && tk.Text == "minmax")
        {
            var args = TokenStream.SplitCommas(t, s + 1, e - 1);
            if (args.Count != 2)
                return null;
            var mn = TrackSize1(t, Skip(t, args[0].s, args[0].e), args[0].e, u);
            var mx = TrackSize1(t, Skip(t, args[1].s, args[1].e), args[1].e, u);
            if (mn == null || mx == null)
                return null;
            return new TrackSize { Kind = TrackKind.MinMax, Min = mn, Max = mx };
        }
        if (tk.Type == Tk.Function && tk.Text == "fit-content")
        {
            var n = Calc.Parse(t, s + 1, e - 1);
            if (n == null)
                return null;
            return new TrackSize { Kind = TrackKind.FitContent, L = Calc.ToLen(n, u) };
        }
        var node = Calc.Parse(t, s, e);
        if (node == null)
            return null;
        var l = Calc.ToLen(node, u);
        if (!l.IsLength)
            return null;
        return new TrackSize { Kind = TrackKind.Fixed, L = l };
    }

    private static int Skip(List<Token> t, int s, int e)
    {
        while (s < e && t[s].Type == Tk.Whitespace)
            s++;
        return s;
    }

    public static bool Line(List<Token> t, List<(int s, int e)> cv, out GridLine line)
    {
        line = default;
        if (cv.Count == 1 && t[cv[0].s].IsIdent("auto"))
            return true;
        bool span = false;
        int? num = null;
        string? name = null;
        foreach (var (s, e) in cv)
        {
            var tk = t[s];
            if (tk.IsIdent("span"))
            {
                span = true;
                continue;
            }
            if (tk.Type == Tk.Number && tk.IsInteger)
            {
                num = (int)tk.Num;
                continue;
            }
            if (tk.Type == Tk.Ident)
            {
                name = tk.Text;
                continue;
            }
            return false;
        }
        if (span)
        {
            line = new GridLine(0, Math.Max(1, num ?? 1), name);
            return true;
        }
        if (num is int n)
        {
            if (n == 0)
                return false;
            line = new GridLine(n, 0, name);
            return true;
        }
        if (name != null)
        {
            line = new GridLine(0, 0, name);
            return true;
        }
        return false;
    }
}

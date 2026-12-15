using System.Globalization;
using BdvEngine.CanvasRaster;

namespace BdvEngine;

/// <summary>
/// A canvas fill/stroke style: a CSS colour string, a <see cref="CanvasGradient"/> or a <see cref="CanvasPattern"/>.
/// Assign any of them directly (implicit conversions): <c>ctx.fillStyle = "#c33"; ctx.fillStyle = gradient;</c>.
/// Reading it back gives the JS serialisation via <see cref="ToString"/> ("#cc3333", "rgba(0, 0, 0, 0.5)").
/// An unparsable colour string is ignored by the setter, exactly like the browser.
/// </summary>
public sealed class CanvasStyle
{
    internal readonly CssColor Color;
    internal readonly CanvasGradient? Gradient;
    internal readonly CanvasPattern? Pattern;
    internal readonly bool Valid;

    private CanvasStyle(CssColor c)
    {
        Color = c;
        Valid = true;
    }
    private CanvasStyle(CanvasGradient g)
    {
        Gradient = g;
        Valid = true;
    }
    private CanvasStyle(CanvasPattern p)
    {
        Pattern = p;
        Valid = true;
    }
    private CanvasStyle()
    {
        Valid = false;
    }

    public bool IsColor => Gradient == null && Pattern == null;

    // [malleus-perf2] styles are immutable: the same string (a literal set again every paint) or gradient object gets the same
    // style object — no allocation per assignment.
    // [perf-canvas] A lock-free direct-mapped cache like CssColor's (the ConcurrentDictionary's `.Count` on every miss took all
    // of its locks): a slot holds a style with the string it was made from, replaced by one reference write.
    private readonly string? _src;
    private CanvasStyle(CssColor c, string src)
    {
        Color = c;
        Valid = true;
        _src = src;
    }
    private CanvasStyle(string src)
    {
        Valid = false;
        _src = src;
    }
    private const int StyleSlots = 2048;   // a power of two
    private static readonly CanvasStyle?[] _byString = new CanvasStyle?[StyleSlots];
    private static readonly CanvasStyle _invalidNull = new();
    public static implicit operator CanvasStyle(string? css)
    {
        if (css == null)
            return _invalidNull;
        ref CanvasStyle? slot = ref _byString[css.GetHashCode() & (StyleSlots - 1)];
        var st = Volatile.Read(ref slot);
        if (st is not null && (ReferenceEquals(st._src, css) || string.Equals(st._src, css, StringComparison.Ordinal)))
            return st;
        st = CssColor.TryParse(css, out var c) ? new CanvasStyle(c, css) : new CanvasStyle(css);
        Volatile.Write(ref slot, st);
        return st;
    }
    public static implicit operator CanvasStyle(CssColor c) => new(c);
    public static implicit operator CanvasStyle(CanvasGradient g) => g.Style ??= new(g);
    public static implicit operator CanvasStyle(CanvasPattern p) => new(p);

    public override string ToString() => Gradient != null ? "[object CanvasGradient]" : Pattern != null ? "[object CanvasPattern]" : Color.ToString();
    public override bool Equals(object? obj) => obj switch
    {
        CanvasStyle s => s.Gradient == Gradient && s.Pattern == Pattern && (Gradient != null || Pattern != null || s.Color.Equals(Color)),
        string str => ToString() == ((CanvasStyle)str).ToString(),
        _ => false,
    };
    public override int GetHashCode() => ToString().GetHashCode();
    public static bool operator ==(CanvasStyle? a, string? b) => a is not null && b is not null && a.Equals(b);
    public static bool operator !=(CanvasStyle? a, string? b) => !(a == b);
}

/// <summary>A gradient from <c>createLinearGradient / createRadialGradient / createConicGradient</c>.</summary>
public sealed class CanvasGradient
{
    internal GradientKind Kind;
    internal double X0, Y0, R0, X1, Y1, R1, Angle;
    internal readonly List<(float t, CssColor c)> Stops = new();
    internal CanvasStyle? Style;   // [malleus-perf2] the one style wrapping this gradient

    /// <summary>[malleus-perf2] Make this a new linear gradient with no stops (what <c>createLinearGradient</c> returns) — for a
    /// canvas animated every frame that keeps its gradient objects instead of making new ones per paint.</summary>
    public CanvasGradient ResetLinear(double x0, double y0, double x1, double y1)
    {
        Kind = GradientKind.Linear;
        X0 = x0;
        Y0 = y0;
        R0 = 0;
        X1 = x1;
        Y1 = y1;
        R1 = 0;
        Angle = 0;
        Stops.Clear();
        return this;
    }
    /// <summary>[malleus-perf2] Make this a new radial gradient with no stops (what <c>createRadialGradient</c> returns).</summary>
    public CanvasGradient ResetRadial(double x0, double y0, double r0, double x1, double y1, double r1)
    {
        Kind = GradientKind.Radial;
        X0 = x0;
        Y0 = y0;
        R0 = r0;
        X1 = x1;
        Y1 = y1;
        R1 = r1;
        Angle = 0;
        Stops.Clear();
        return this;
    }

    internal CanvasGradient(GradientKind kind, double x0, double y0, double r0, double x1, double y1, double r1, double angle)
    {
        Kind = kind;
        X0 = x0;
        Y0 = y0;
        R0 = r0;
        X1 = x1;
        Y1 = y1;
        R1 = r1;
        Angle = angle;
    }

    /// <summary>Add a colour stop. Throws (IndexSizeError) for an offset outside 0..1 and (SyntaxError) for a bad colour.</summary>
    public void addColorStop(double offset, string color)
    {
        if (!double.IsFinite(offset) || offset < 0 || offset > 1)
            throw new ArgumentOutOfRangeException(nameof(offset), "IndexSizeError: The provided value is outside the range (0.0, 1.0).");
        if (!CssColor.TryParse(color, out var c))
            throw new FormatException($"SyntaxError: The value provided ('{color}') could not be parsed as a color.");
        float t = (float)offset;
        int i = Stops.Count;
        while (i > 0 && Stops[i - 1].t > t)
            i--;   // stable insert by offset
        Stops.Insert(i, (t, c));
    }

    public void AddColorStop(double offset, string color) => addColorStop(offset, color);

    /// <summary>[malleus-perf2] A colour stop from a colour value (no string to build and parse: a canvas animated every frame
    /// computes its alphas — <c>new CssColor(255, 190, 90, a)</c> is what <c>"rgba(255,190,90,a)"</c> parses to).</summary>
    public void addColorStop(double offset, CssColor c)
    {
        if (!double.IsFinite(offset) || offset < 0 || offset > 1)
            throw new ArgumentOutOfRangeException(nameof(offset), "IndexSizeError: The provided value is outside the range (0.0, 1.0).");
        float t = (float)offset;
        int i = Stops.Count;
        while (i > 0 && Stops[i - 1].t > t)
            i--;   // stable insert by offset
        Stops.Insert(i, (t, c));
    }
}

/// <summary>A repeating image from <c>createPattern</c> (a snapshot of the source at creation time).</summary>
public sealed class CanvasPattern
{
    internal readonly byte[] Premul;
    internal readonly int W, H;
    internal readonly TileMode TileX, TileY;
    internal Affine Transform = Affine.Identity;

    internal CanvasPattern(byte[] premul, int w, int h, TileMode tx, TileMode ty)
    {
        Premul = premul;
        W = w;
        H = h;
        TileX = tx;
        TileY = ty;
    }

    private byte[]? _bordered;
    /// <summary>Blink's ImagePattern for non-repeating axes: the tile padded by 1 transparent pixel on those axes, then
    /// sampled with clamp (it fades out bilinearly like decal; Chrome samples it bilinearly at every quality).</summary>
    internal (byte[] Px, int W, int H, int Bx, int By) Bordered()
    {
        int bx = TileX == TileMode.Repeat ? 0 : 1, by = TileY == TileMode.Repeat ? 0 : 1;
        int bw = W + 2 * bx, bh = H + 2 * by;
        if (_bordered == null)
        {
            var px = new byte[bw * bh * 4];
            for (int y = 0; y < H; y++)
                Array.Copy(Premul, y * W * 4, px, ((y + by) * bw + bx) * 4, W * 4);
            _bordered = px;
        }
        return (_bordered, bw, bh, bx, by);
    }

    /// <summary>Pattern-space transform (JS <c>pattern.setTransform(matrix)</c>).</summary>
    public void setTransform(DOMMatrix? m = null) => Transform = m == null ? Affine.Identity : m.ToAffine();
    public void SetTransform(DOMMatrix? m = null) => setTransform(m);
}

/// <summary>2D DOMMatrix (a b c d e f). <c>getTransform()</c> returns one; <c>setTransform(m)</c> accepts one.</summary>
public sealed class DOMMatrix
{
    public double a = 1, b, c, d = 1, e, f;

    public DOMMatrix()
    {
    }
    public DOMMatrix(double a, double b, double c, double d, double e, double f)
    {
        this.a = a;
        this.b = b;
        this.c = c;
        this.d = d;
        this.e = e;
        this.f = f;
    }
    public DOMMatrix(double[] init) : this(init[0], init[1], init[2], init[3], init[4], init[5]) { }

    internal static DOMMatrix From(in Affine m) => new(m.A, m.B, m.C, m.D, m.E, m.F);
    internal Affine ToAffine() => new(a, b, c, d, e, f);

    public double m11
    {
        get => a; set => a = value;
    }
    public double m12
    {
        get => b; set => b = value;
    }
    public double m21
    {
        get => c; set => c = value;
    }
    public double m22
    {
        get => d; set => d = value;
    }
    public double m41
    {
        get => e; set => e = value;
    }
    public double m42
    {
        get => f; set => f = value;
    }
    public bool is2D => true;
    public bool isIdentity => a == 1 && b == 0 && c == 0 && d == 1 && e == 0 && f == 0;

    public DOMMatrix multiply(DOMMatrix o) => From(ToAffine().Multiply(o.ToAffine()));
    public DOMMatrix inverse() => From(ToAffine().Invert());
    public DOMMatrix translate(double tx, double ty = 0) => From(ToAffine().Multiply(new Affine(1, 0, 0, 1, tx, ty)));
    public DOMMatrix scale(double sx, double? sy = null) => From(ToAffine().Multiply(new Affine(sx, 0, 0, sy ?? sx, 0, 0)));
    public DOMMatrix rotate(double degrees)
    {
        double r = degrees * Math.PI / 180, cs = Math.Cos(r), sn = Math.Sin(r);
        return From(ToAffine().Multiply(new Affine(cs, sn, -sn, cs, 0, 0)));
    }
    public (double x, double y) transformPoint(double x, double y) => (a * x + c * y + e, b * x + d * y + f);
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"matrix({a}, {b}, {c}, {d}, {e}, {f})");
}

/// <summary>JS <c>TextMetrics</c>.</summary>
public sealed class TextMetrics
{
    public double width
    {
        get; internal set;
    }
    public double actualBoundingBoxLeft
    {
        get; internal set;
    }
    public double actualBoundingBoxRight
    {
        get; internal set;
    }
    public double actualBoundingBoxAscent
    {
        get; internal set;
    }
    public double actualBoundingBoxDescent
    {
        get; internal set;
    }
    public double fontBoundingBoxAscent
    {
        get; internal set;
    }
    public double fontBoundingBoxDescent
    {
        get; internal set;
    }
    public double emHeightAscent
    {
        get; internal set;
    }
    public double emHeightDescent
    {
        get; internal set;
    }
    public double hangingBaseline
    {
        get; internal set;
    }
    public double alphabeticBaseline
    {
        get; internal set;
    }
    public double ideographicBaseline
    {
        get; internal set;
    }
}

/// <summary>
/// JS <c>Uint8ClampedArray</c>: assigning a number clamps to 0..255 and rounds half-to-even, so
/// <c>d[i] = lo + (hi - lo) * n</c> ports verbatim. <see cref="Bytes"/> is the raw backing array for fast loops.
/// </summary>
public sealed class Uint8ClampedArray : IEnumerable<double>
{
    public readonly byte[] Bytes;
    public Uint8ClampedArray(int length)
    {
        Bytes = new byte[length];
    }
    public Uint8ClampedArray(byte[] bytes)
    {
        Bytes = bytes;
    }
    public int length => Bytes.Length;
    public int Length => Bytes.Length;

    public double this[int i]
    {
        get => Bytes[i];
        set => Bytes[i] = Clamp(value);
    }

    /// <summary>JS element access by number (tsnet): out of range / non-integral reads are NaN (undefined), such writes are ignored.</summary>
    public double this[double index]
    {
        get
        {
            int i = (int)index;
            return (uint)i < (uint)Bytes.Length && i == index ? Bytes[i] : double.NaN;
        }
        set
        {
            int i = (int)index;
            if ((uint)i < (uint)Bytes.Length && i == index)
                Bytes[i] = Clamp(value);
        }
    }
    /// <summary>Element access by an int index (tsnet int locals; negative → out of range).</summary>
    public double this[uint index]
    {
        get => index < (uint)Bytes.Length ? Bytes[index] : double.NaN;
        set
        {
            if (index < (uint)Bytes.Length)
                Bytes[index] = Clamp(value);
        }
    }
    /// <summary><c>a[i] = intValue</c> (tsnet typed store): clamped to 0..255; the value of the assignment is the int.</summary>
    public int SetI(uint index, int value)
    {
        if (index < (uint)Bytes.Length)
            Bytes[index] = (byte)Math.Clamp(value, 0, 255);
        return value;
    }
    /// <summary><c>a[i] = src[j]</c> between clamped arrays (tsnet).</summary>
    public double Move(uint i, Uint8ClampedArray src, uint j)
    {
        if (j < (uint)src.Bytes.Length)
        {
            byte v = src.Bytes[j];
            if (i < (uint)Bytes.Length)
                Bytes[i] = v;
            return v;
        }
        if (i < (uint)Bytes.Length)
            Bytes[i] = 0;
        return double.NaN;
    }
    public double? MoveN(uint i, Uint8ClampedArray src, uint j)
    {
        double v = Move(i, src, j);
        return double.IsNaN(v) ? null : v;
    }

    public static byte Clamp(double v)
    {
        if (!(v > 0))
            return 0;          // NaN and ≤ 0
        if (v >= 255)
            return 255;
        return (byte)Math.Round(v, MidpointRounding.ToEven);
    }

    public void set(Uint8ClampedArray src, int offset = 0) => Array.Copy(src.Bytes, 0, Bytes, offset, src.Bytes.Length);

    // JS ArrayBuffer access: `new Uint32Array(imageData.data.buffer)` packs pixels as 32-bit words — the view must
    // write these very bytes. tsnet's ArrayBuffer is the typed array owning the storage (Three.TypedArray.BufferOf), so
    // the buffer here is one Three.Uint8ClampedArray wrapping Bytes (shared, live both ways; the same object on every
    // read), made by the web plugin (WebHooks.ArrayBufferOver).
    private object? _bufferView;
    /// <summary>JS <c>data.buffer</c>: the storage as a tsnet ArrayBuffer (views created over it share <see cref="Bytes"/>).</summary>
    public object buffer => _bufferView ??= MakeBufferView();

    private object MakeBufferView()
    {
        if (WebHooks.ArrayBufferOver is not { } arrayBufferOver)
            throw new InvalidOperationException(
                "ImageData.data.buffer needs the BdvEngine.WebCompat plugin (tsnet typed arrays).");
        return arrayBufferOver(Bytes);
    }
    /// <summary>JS <c>data.byteLength</c>.</summary>
    public double byteLength => Bytes.Length;
    /// <summary>JS <c>data.byteOffset</c> (ImageData owns its whole buffer).</summary>
    public double byteOffset => 0;
    public void fill(double v, int start = 0, int? end = null) => Array.Fill(Bytes, Clamp(v), start, (end ?? Bytes.Length) - start);
    public static implicit operator byte[](Uint8ClampedArray a) => a.Bytes;
    /// <summary>JS iteration (<c>for…of</c>, <c>Array.from</c>, spread): the element values as numbers.</summary>
    public IEnumerator<double> GetEnumerator()
    {
        for (int i = 0; i < Bytes.Length; i++)
            yield return Bytes[i];
    }
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>JS <c>ImageData</c>: straight-alpha RGBA8, row 0 = top.</summary>
public sealed class ImageData
{
    public readonly int width, height;
    public readonly Uint8ClampedArray data;
    public string colorSpace => "srgb";

    public ImageData(int width, int height)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "IndexSizeError: The source width/height is 0.");
        this.width = width;
        this.height = height;
        data = new Uint8ClampedArray(width * height * 4);
    }

    public ImageData(Uint8ClampedArray data, int width, int? height = null)
    {
        int h = height ?? data.length / 4 / width;
        if (data.length != width * h * 4)
            throw new ArgumentException("IndexSizeError: The input data length is not a multiple of (4 * width).");
        this.width = width;
        this.height = h;
        this.data = data;
    }

    public ImageData(byte[] rgba, int width, int height) : this(new Uint8ClampedArray(rgba), width, (int?)height) { }
}

/// <summary>Chrome's <c>CanvasPath</c> methods shared by the context and <see cref="CanvasPath"/>.</summary>
public interface ICanvasPathMethods
{
    void moveTo(double x, double y);
    void lineTo(double x, double y);
    void quadraticCurveTo(double cpx, double cpy, double x, double y);
    void bezierCurveTo(double cp1x, double cp1y, double cp2x, double cp2y, double x, double y);
    void arc(double x, double y, double radius, double startAngle, double endAngle, bool counterclockwise = false);
    void arcTo(double x1, double y1, double x2, double y2, double radius);
    void ellipse(double x, double y, double radiusX, double radiusY, double rotation, double startAngle, double endAngle, bool counterclockwise = false);
    void rect(double x, double y, double w, double h);
    void closePath();
}

/// <summary>
/// The HTML <c>Path2D</c> (named <c>CanvasPath</c> because <see cref="BdvEngine.Path2D"/> is the three.js-style
/// curve path). Build it like JS (<c>p.moveTo(...); p.arc(...)</c>) or from SVG path data
/// (<c>new CanvasPath("M10 10 h 80 v 80 Z")</c>), then <c>ctx.fill(p)</c> / <c>ctx.stroke(p)</c> / <c>ctx.clip(p)</c>.
/// </summary>
public sealed class CanvasPath : ICanvasPathMethods
{
    internal readonly PathData Data = new();

    public CanvasPath()
    {
    }
    public CanvasPath(CanvasPath other)
    {
        Data.CopyFrom(other.Data);
    }
    /// <summary>Parse SVG path data (all commands incl. arcs; invalid data stops at the error like the browser).</summary>
    public CanvasPath(string svgPathData)
    {
        SvgPath.Parse(svgPathData, Data);
    }

    public void moveTo(double x, double y) => PathOps.MoveTo(Data, Affine.Identity, x, y);
    public void lineTo(double x, double y) => PathOps.LineTo(Data, Affine.Identity, x, y);
    public void quadraticCurveTo(double cpx, double cpy, double x, double y) => PathOps.QuadTo(Data, Affine.Identity, cpx, cpy, x, y);
    public void bezierCurveTo(double cp1x, double cp1y, double cp2x, double cp2y, double x, double y) => PathOps.CubicTo(Data, Affine.Identity, cp1x, cp1y, cp2x, cp2y, x, y);
    public void arc(double x, double y, double radius, double startAngle, double endAngle, bool counterclockwise = false) => PathOps.Arc(Data, Affine.Identity, x, y, radius, startAngle, endAngle, counterclockwise);
    public void arcTo(double x1, double y1, double x2, double y2, double radius) => PathOps.ArcToTangent(Data, Affine.Identity, x1, y1, x2, y2, radius);
    public void ellipse(double x, double y, double radiusX, double radiusY, double rotation, double startAngle, double endAngle, bool counterclockwise = false)
        => PathOps.Ellipse(Data, Affine.Identity, x, y, radiusX, radiusY, rotation, startAngle, endAngle, counterclockwise);
    public void rect(double x, double y, double w, double h) => PathOps.Rect(Data, Affine.Identity, x, y, w, h);
    public void roundRect(double x, double y, double w, double h, double radii) => PathOps.RoundRect(Data, Affine.Identity, x, y, w, h, new[] { (radii, radii) });
    public void roundRect(double x, double y, double w, double h, params double[] radii) => PathOps.RoundRect(Data, Affine.Identity, x, y, w, h, Canvas2D.Radii(radii));
    /// <summary>roundRect with radii as JS passes them dynamically: a number or an array of numbers / <c>{ x, y }</c>.</summary>
    public void roundRect(double x, double y, double w, double h, object? radii) => PathOps.RoundRect(Data, Affine.Identity, x, y, w, h, Canvas2D.Radii(radii));
    public void closePath() => PathOps.ClosePath(Data);
    /// <summary>Append another path, optionally transformed (JS <c>addPath(path, matrix)</c>).</summary>
    public void addPath(CanvasPath path, DOMMatrix? transform = null) => Data.AddPath(path.Data, transform?.ToAffine() ?? Affine.Identity);
}

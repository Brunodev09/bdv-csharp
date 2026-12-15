using System.Globalization;
using BdvEngine.CanvasRaster;

namespace BdvEngine;

/// <summary>
/// CPU implementation of the HTML Canvas 2D API, faithful to Chrome's software (Skia) canvas, so painting code ports
/// from JS/TS verbatim. The object is both the canvas and its 2D context: members are spelled exactly like JS
/// (camelCase) — <c>ctx.fillStyle = "#4f8a26"; ctx.beginPath(); ctx.arc(x, y, r, 0, Math.PI * 2); ctx.fill();</c>.
/// Pixels are premultiplied sRGB internally (blending in sRGB space, like Chrome); <c>getImageData</c>,
/// <see cref="ToRgbaImage"/>, <see cref="SavePng"/> and <see cref="ToTexture"/> give straight alpha.
/// See AGENTS.md "Canvas 2D" for the JS → C# porting table.
/// </summary>
public sealed partial class Canvas2D : ICanvasPathMethods
{
    private int _w, _h;
    private Surface _surface;
    private readonly Scan _scan = new();
    private readonly PathData _path = new();           // current default path, device space
    private State _s = new();
    private readonly Stack<State> _stack = new();
    private int _version;                              // bumped on every pixel change (texture re-upload)

    /// <summary>Create a transparent canvas (JS <c>document.createElement('canvas')</c> + width/height + getContext('2d')).</summary>
    public Canvas2D(int width, int height)
    {
        if (width < 0 || height < 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        _w = Math.Max(0, width);
        _h = Math.Max(0, height);
        _surface = new Surface(Math.Max(1, _w), Math.Max(1, _h));
        _scan.Width = _w;
        _scan.Height = _h;
    }

    public static Canvas2D Create(int width, int height) => new(width, height);

    // ── canvas element surface ──────────────────────────────────────────────────

    /// <summary>Canvas width. Setting it (even to the same value) clears the canvas and resets the state, like JS.</summary>
    public int width
    {
        get => _w; set => Resize(value, _h);
    }
    /// <summary>Canvas height. Setting it clears the canvas and resets the state.</summary>
    public int height
    {
        get => _h; set => Resize(_w, value);
    }
    public int Width => _w;
    public int Height => _h;
    /// <summary>JS <c>ctx.canvas</c> — the same object.</summary>
    public Canvas2D canvas => this;
    /// <summary>JS <c>canvas.getContext('2d', options)</c> — returns this. With <see cref="EmulateChromeGpuCanvas"/> (web pages)
    /// the first call picks Chrome's raster mode from <c>willReadFrequently</c> (an OffscreenCanvas: always the GPU's).</summary>
    public Canvas2D getContext(string contextId = "2d", object? options = null)
    {
        ChooseRasterMode(options, offscreen: true);
        return this;
    }

    // ── Chrome's accelerated canvas ────────────────────────────────────────────────
    /// <summary>Web pages (the web host sets it): canvases blend like Chrome's GPU-accelerated 2D canvas, which a page's
    /// canvas is unless it asked for <c>willReadFrequently: true</c> (Chrome 154, Metal): a semi-transparent solid fill
    /// is blended in float (round((s·a + d·(1 − a))·255), the colour's alpha 8-bit, globalAlpha as is) instead of Skia's
    /// software blitter arithmetic. An HTML canvas without the attribute moves to the software path after its second
    /// getImageData (Chrome's readback heuristic); an OffscreenCanvas stays accelerated. Off: Chrome's software canvas
    /// (the gates' references).</summary>
    public static bool EmulateChromeGpuCanvas;
    /// <summary>This canvas blends like Chrome's GPU canvas (see <see cref="EmulateChromeGpuCanvas"/>).</summary>
    public bool GpuBlend
    {
        get; set;
    }
    private bool _modeChosen;
    private int _readbacksToSoftware;   // 0: never; n: GpuBlend off after the n-th getImageData

    /// <summary>The page's first <c>getContext('2d', options)</c>: Chrome's raster mode for this canvas.</summary>
    internal void ChooseRasterMode(object? options, bool offscreen)
    {
        if (_modeChosen)
            return;
        _modeChosen = true;
        bool? wrf = null;
        if (options != null)
        {
            try
            {
                wrf = WebHooks.JsOptionTruthy?.Invoke(options, "willReadFrequently");
            }
            catch { }
        }
        _willReadFrequently = wrf == true;   // [perf-canvas] such a canvas stays on the CPU raster (Chrome: a software canvas)
        if (!EmulateChromeGpuCanvas)
            return;
        GpuBlend = wrf != true;
        // Chrome 154: no attribute → software from the second getImageData on (and at every later one: drawing an
        // accelerated canvas into a software canvas accelerates it again); willReadFrequently starts in software (until an
        // accelerated canvas is drawn into it); false / OffscreenCanvas: always accelerated
        _readbacksToSoftware = wrf == null && !offscreen ? 2 : 0;
    }
    private int _readbacks;
    private void NoteReadback()
    {
        _readbacks++;
        if (GpuBlend && _readbacksToSoftware > 0 && _readbacks >= _readbacksToSoftware)
            GpuBlend = false;
    }

    private void Resize(int w, int h)
    {
        _w = Math.Max(0, w);
        _h = Math.Max(0, h);
        _surface = new Surface(Math.Max(1, _w), Math.Max(1, _h));
        _scan.Width = _w;
        _scan.Height = _h;
        _s = new State();
        _stack.Clear();
        _path.Reset();
        _gpu?.Reset();   // [perf-canvas] the cleared CPU surface is current; pending GPU draws are dropped
        _version++;
    }

    /// <summary>JS <c>ctx.reset()</c>: clear pixels, state stack and path.</summary>
    public void reset() => Resize(_w, _h);

    // ── state ───────────────────────────────────────────────────────────────────

    private sealed class State
    {
        public Affine Ctm = Affine.Identity;   // Blink's double-precision state transform (getTransform, path updates)
        public Affine Dev = Affine.Identity;   // SkCanvas matrix: float-valued, built with Skia's float ops (device mapping)
        public CanvasStyle Fill = "#000000", Stroke = "#000000";
        public double LineWidth = 1, MiterLimit = 10, DashOffset;
        public double[] Dash = Array.Empty<double>();
        public LineCapKind Cap = LineCapKind.Butt;
        public LineJoinKind Join = LineJoinKind.Miter;
        public double GlobalAlpha = 1;
        public BlendOp Op = BlendOp.SourceOver;
        public string Filter = "none";
        public List<FilterOp>? Filters;
        public double ShadowBlur, ShadowOffsetX, ShadowOffsetY;
        public CssColor ShadowColor = CssColor.Transparent;
        public bool Smoothing = true;
        public string SmoothingQuality = "low";
        public string Font = "10px sans-serif";
        public FontSpec? FontParsed;
        public string TextAlign = "start", TextBaseline = "alphabetic", Direction = "ltr", FontKerning = "auto";
        public double LetterSpacing, WordSpacing;
        public ClipMask? Clip;   // immutable, shared between saved states
        public int ClipL => Clip?.L ?? 0;
        public int ClipT => Clip?.T ?? 0;
        public int ClipR => Clip?.R ?? int.MaxValue;
        public int ClipB => Clip?.B ?? int.MaxValue;
        public bool ClipAA => Clip?.AA ?? false;

        public State Clone() => (State)MemberwiseClone();
    }

    /// <summary>Fill style: CSS colour string, <see cref="CanvasGradient"/> or <see cref="CanvasPattern"/>.</summary>
    public CanvasStyle fillStyle
    {
        get => _s.Fill; set
        {
            if (value != null && value.Valid)
                _s.Fill = value;
        }
    }
    /// <summary>Stroke style: CSS colour string, <see cref="CanvasGradient"/> or <see cref="CanvasPattern"/>.</summary>
    public CanvasStyle strokeStyle
    {
        get => _s.Stroke; set
        {
            if (value != null && value.Valid)
                _s.Stroke = value;
        }
    }

    public double lineWidth
    {
        get => _s.LineWidth; set
        {
            if (double.IsFinite(value) && value > 0)
                _s.LineWidth = value;
        }
    }
    public double miterLimit
    {
        get => _s.MiterLimit; set
        {
            if (double.IsFinite(value) && value > 0)
                _s.MiterLimit = value;
        }
    }
    public double lineDashOffset
    {
        get => _s.DashOffset; set
        {
            if (double.IsFinite(value))
                _s.DashOffset = value;
        }
    }

    public string lineCap
    {
        get => _s.Cap switch { LineCapKind.Round => "round", LineCapKind.Square => "square", _ => "butt" };
        set
        {
            switch (value)
            {
                case "butt":
                    _s.Cap = LineCapKind.Butt;
                    break;
                case "round":
                    _s.Cap = LineCapKind.Round;
                    break;
                case "square":
                    _s.Cap = LineCapKind.Square;
                    break;
            }
        }
    }

    public string lineJoin
    {
        get => _s.Join switch { LineJoinKind.Round => "round", LineJoinKind.Bevel => "bevel", _ => "miter" };
        set
        {
            switch (value)
            {
                case "miter":
                    _s.Join = LineJoinKind.Miter;
                    break;
                case "round":
                    _s.Join = LineJoinKind.Round;
                    break;
                case "bevel":
                    _s.Join = LineJoinKind.Bevel;
                    break;
            }
        }
    }

    /// <summary>JS <c>setLineDash([a, b, ...])</c>; an odd count is repeated, negative/non-finite values are ignored.</summary>
    public void setLineDash(params double[] segments)
    {
        foreach (var v in segments)
        if (!double.IsFinite(v) || v < 0)
            return;
        _s.Dash = segments.Length % 2 == 1 ? segments.Concat(segments).ToArray() : (double[])segments.Clone();
    }
    public void setLineDash(int[] segments) => setLineDash(segments.Select(v => (double)v).ToArray());
    public void setLineDash(IEnumerable<double> segments) => setLineDash(segments.ToArray());
    public double[] getLineDash() => (double[])_s.Dash.Clone();

    public double globalAlpha
    {
        get => _s.GlobalAlpha; set
        {
            if (double.IsFinite(value) && value >= 0 && value <= 1)
                _s.GlobalAlpha = value;
        }
    }

    public string globalCompositeOperation
    {
        get => Blend.Name(_s.Op);
        set
        {
            if (value != null && Blend.TryParse(value, out var op))
                _s.Op = op;
        }
    }

    public double shadowBlur
    {
        get => _s.ShadowBlur; set
        {
            if (double.IsFinite(value) && value >= 0)
                _s.ShadowBlur = value;
        }
    }
    public double shadowOffsetX
    {
        get => _s.ShadowOffsetX; set
        {
            if (double.IsFinite(value))
                _s.ShadowOffsetX = value;
        }
    }
    public double shadowOffsetY
    {
        get => _s.ShadowOffsetY; set
        {
            if (double.IsFinite(value))
                _s.ShadowOffsetY = value;
        }
    }
    public string shadowColor
    {
        get => _s.ShadowColor.ToString(); set
        {
            if (CssColor.TryParse(value, out var c))
                _s.ShadowColor = c;
        }
    }

    public bool imageSmoothingEnabled
    {
        get => _s.Smoothing; set => _s.Smoothing = value;
    }
    public string imageSmoothingQuality
    {
        get => _s.SmoothingQuality; set
        {
            if (value is "low" or "medium" or "high")
                _s.SmoothingQuality = value;
        }
    }

    /// <summary>CSS filter string: <c>blur(4px)</c>, <c>brightness(1.2)</c>, <c>contrast()</c>, <c>grayscale()</c>,
    /// <c>sepia()</c>, <c>saturate()</c>, <c>hue-rotate(deg)</c>, <c>invert()</c>, <c>opacity()</c>, <c>drop-shadow(dx dy blur color)</c>, <c>none</c>.</summary>
    public string filter
    {
        get => _s.Filter;
        set
        {
            if (value == null)
                return;
            var f = FilterOp.ParseList(value);
            if (f == null)
                return;
            _s.Filter = value;
            _s.Filters = f.Count == 0 ? null : f;
        }
    }

    public void save() => _stack.Push(_s.Clone());

    public void restore()
    {
        if (_stack.Count == 0)
            return;
        // Blink keeps the current path in user space: map it out with the old CTM and back with the restored one.
        if (_s.Ctm.IsInvertible)
            TransformPath(_s.Ctm);
        var popped = _s.Clip;
        _s = _stack.Pop();
        if (_s.Ctm.IsInvertible)
            TransformPath(_s.Ctm.Invert());
        if (!ReferenceEquals(popped, _s.Clip))
            RecycleClip(popped);   // [wyrdmark-perf-ui] a clip set after the save() is unreachable now
    }

    // ── transforms ──────────────────────────────────────────────────────────────
    // Two matrices, like Chrome: the double-precision state transform (getTransform, keeping the user-space path
    // fixed on the canvas) and the float SkCanvas matrix built with Skia's float operations (actual device mapping).

    private void TransformPath(in Affine m)
    {
        if (_path.IsEmpty || m.IsIdentity)
            return;
        _path.Transform(m);   // blink::Path::Transform → SkPath::transform (float)
    }

    private static Affine PreTranslateF(in Affine m, float x, float y)
    {
        float a = (float)m.A, b = (float)m.B, c = (float)m.C, d = (float)m.D, e = (float)m.E, f = (float)m.F;
        return new Affine(a, b, c, d, a * x + (c * y + e), b * x + (d * y + f));
    }

    private static Affine PreScaleF(in Affine m, float sx, float sy)
        => new((float)m.A * sx, (float)m.B * sx, (float)m.C * sy, (float)m.D * sy, (float)m.E, (float)m.F);

    /// <summary>SkM44::setConcat(m, r) restricted to 2D (float, Skia's summation order).</summary>
    private static Affine ConcatF(in Affine m, float ra, float rb, float rc, float rd, float re, float rf)
    {
        float a = (float)m.A, b = (float)m.B, c = (float)m.C, d = (float)m.D, e = (float)m.E, f = (float)m.F;
        return new Affine(a * ra + c * rb, b * ra + d * rb, a * rc + c * rd, b * rc + d * rd, a * re + (c * rf + e), b * re + (d * rf + f));
    }

    public void translate(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return;
        if (!_s.Ctm.IsInvertible)
            return;
        var nt = _s.Ctm.Multiply(new Affine(1, 0, 0, 1, x, y));
        if (nt.Equals(_s.Ctm))
            return;
        _s.Ctm = nt;
        if (!nt.IsInvertible)
            return;
        _s.Dev = PreTranslateF(_s.Dev, (float)x, (float)y);
        TransformPath(new Affine(1, 0, 0, 1, -x, -y));
    }

    public void scale(double x, double y)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y))
            return;
        if (!_s.Ctm.IsInvertible)
            return;
        var nt = _s.Ctm.Multiply(new Affine(x, 0, 0, y, 0, 0));
        if (nt.Equals(_s.Ctm))
            return;
        _s.Ctm = nt;
        if (!nt.IsInvertible)
            return;
        _s.Dev = PreScaleF(_s.Dev, (float)x, (float)y);
        TransformPath(new Affine(1.0 / x, 0, 0, 1.0 / y, 0, 0));
    }

    public void rotate(double angle)
    {
        if (!double.IsFinite(angle))
            return;
        if (!_s.Ctm.IsInvertible)
            return;
        double c = Math.Cos(angle), s = Math.Sin(angle);
        var nt = _s.Ctm.Multiply(new Affine(c, s, -s, c, 0, 0));
        if (nt.Equals(_s.Ctm))
            return;
        _s.Ctm = nt;
        if (!nt.IsInvertible)
            return;
        // SkCanvas::rotate(degrees): SkMatrix::setRotate in float, sin/cos snapped to zero
        float deg = (float)(angle * (180.0 / Math.PI));
        float rad = deg * (MathF.PI / 180f);
        float sn = Geom.SinSnapToZero(rad), cs = Geom.CosSnapToZero(rad);
        _s.Dev = ConcatF(_s.Dev, cs, sn, -sn, cs, 0, 0);
        TransformPath(new Affine(Math.Cos(-angle), Math.Sin(-angle), -Math.Sin(-angle), Math.Cos(-angle), 0, 0));
    }

    public void transform(double a, double b, double c, double d, double e, double f)
    {
        if (!(double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && double.IsFinite(d) && double.IsFinite(e) && double.IsFinite(f)))
            return;
        if (!_s.Ctm.IsInvertible)
            return;
        var t = new Affine(a, b, c, d, e, f);
        var nt = _s.Ctm.Multiply(t);
        if (nt.Equals(_s.Ctm))
            return;
        _s.Ctm = nt;
        if (!nt.IsInvertible)
            return;
        _s.Dev = ConcatF(_s.Dev, (float)a, (float)b, (float)c, (float)d, (float)e, (float)f);
        TransformPath(t.Invert());
    }

    public void setTransform(double a, double b, double c, double d, double e, double f)
    {
        if (!(double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(c) && double.IsFinite(d) && double.IsFinite(e) && double.IsFinite(f)))
            return;
        resetTransform();
        transform(a, b, c, d, e, f);
    }

    public void setTransform(DOMMatrix? m = null)
    {
        if (m == null)
        {
            resetTransform();
            return;
        }
        setTransform(m.a, m.b, m.c, m.d, m.e, m.f);
    }

    public void resetTransform()
    {
        var ctm = _s.Ctm;
        bool invertible = ctm.IsInvertible;
        if (ctm.IsIdentity && invertible)
            return;
        _s.Ctm = Affine.Identity;
        _s.Dev = Affine.Identity;
        if (invertible)
            TransformPath(ctm);
    }

    public DOMMatrix getTransform() => DOMMatrix.From(_s.Ctm);

    // ── path API (current default path, stored in device space like Blink) ───────

    private bool CtmInvertible => _s.Ctm.IsInvertible;

    public void beginPath() => _path.Reset();
    public void closePath() => PathOps.ClosePath(_path);
    public void moveTo(double x, double y)
    {
        if (CtmInvertible)
            PathOps.MoveTo(_path, Affine.Identity, x, y);
    }
    public void lineTo(double x, double y)
    {
        if (CtmInvertible)
            PathOps.LineTo(_path, Affine.Identity, x, y);
    }
    public void quadraticCurveTo(double cpx, double cpy, double x, double y)
    {
        if (CtmInvertible)
            PathOps.QuadTo(_path, Affine.Identity, cpx, cpy, x, y);
    }
    public void bezierCurveTo(double cp1x, double cp1y, double cp2x, double cp2y, double x, double y)
    {
        if (CtmInvertible)
            PathOps.CubicTo(_path, Affine.Identity, cp1x, cp1y, cp2x, cp2y, x, y);
    }
    public void arc(double x, double y, double radius, double startAngle, double endAngle, bool counterclockwise = false)
    {
        if (CtmInvertible)
            PathOps.Arc(_path, Affine.Identity, x, y, radius, startAngle, endAngle, counterclockwise);
    }
    public void arcTo(double x1, double y1, double x2, double y2, double radius)
    {
        if (CtmInvertible)
            PathOps.ArcToTangent(_path, Affine.Identity, x1, y1, x2, y2, radius);
    }
    public void ellipse(double x, double y, double radiusX, double radiusY, double rotation, double startAngle, double endAngle, bool counterclockwise = false)
    {
        if (CtmInvertible)
            PathOps.Ellipse(_path, Affine.Identity, x, y, radiusX, radiusY, rotation, startAngle, endAngle, counterclockwise);
    }
    public void rect(double x, double y, double w, double h)
    {
        if (CtmInvertible)
            PathOps.Rect(_path, Affine.Identity, x, y, w, h);
    }
    /// <summary>roundRect with one radius for all corners.</summary>
    public void roundRect(double x, double y, double w, double h, double radii)
    {
        if (CtmInvertible)
            PathOps.RoundRect(_path, Affine.Identity, x, y, w, h, new[] { (radii, radii) });
    }
    /// <summary>roundRect with 1–4 radii (JS <c>roundRect(x, y, w, h, [tl, tr, br, bl])</c>).</summary>
    public void roundRect(double x, double y, double w, double h, params double[] radii)
    {
        if (CtmInvertible)
            PathOps.RoundRect(_path, Affine.Identity, x, y, w, h, Radii(radii));
    }
    /// <summary>roundRect with elliptical corner radii (JS DOMPointInit {x, y}).</summary>
    public void roundRect(double x, double y, double w, double h, (double x, double y)[] radii)
    {
        if (CtmInvertible)
            PathOps.RoundRect(_path, Affine.Identity, x, y, w, h, radii);
    }

    /// <summary>roundRect with radii as JS passes them dynamically: a number, or an array of numbers / DOMPointInit
    /// <c>{ x, y }</c> (a JS array reached through <c>any</c> used to coerce to NaN: nothing was drawn).</summary>
    public void roundRect(double x, double y, double w, double h, object? radii)
    {
        if (CtmInvertible)
            PathOps.RoundRect(_path, Affine.Identity, x, y, w, h, Radii(radii));
    }

    internal static (double, double)[] Radii(object? r)
    {
        static double Num(object? v) => v switch
        {
            null => 0,
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            bool b => b ? 1 : 0,
            string s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : double.NaN,
            IConvertible c => c.ToDouble(CultureInfo.InvariantCulture),
            _ => double.NaN,
        };
        static (double, double) One(object? v)
        {
            if (v is BdvEngine.Js.IJsObject o && v is not System.Collections.IEnumerable)
            {
                double px = o.__tryGet("x", out var vx) ? Num(vx) : 0, py = o.__tryGet("y", out var vy) ? Num(vy) : 0;
                return (px, py);
            }
            if (v != null && v.GetType().GetProperty("x") is { } pxp && v.GetType().GetProperty("y") is { } pyp)
                return (Num(pxp.GetValue(v)), Num(pyp.GetValue(v)));
            double n = Num(v);
            return (n, n);
        }
        if (r is (double, double)[] pairs)
            return pairs.Length == 0 ? new[] { (0.0, 0.0) } : pairs;
        if (r is double[] ds)
            return Radii(ds);
        if (r is not string && r is System.Collections.IEnumerable list)
        {
            var a = new List<(double, double)>();
            foreach (var v in list)
                a.Add(One(v));
            return a.Count == 0 ? new[] { (0.0, 0.0) } : a.ToArray();
        }
        return new[] { One(r) };
    }

    internal static (double, double)[] Radii(double[] r)
    {
        if (r.Length == 0)
            return new[] { (0.0, 0.0) };
        var a = new (double, double)[r.Length];
        for (int i = 0; i < r.Length; i++)
            a[i] = (r[i], r[i]);
        return a;
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private static string F(double v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>Monotonic change counter (bumped by every drawing call that touches pixels).</summary>
    public int Version => _version;

    /// <summary>A change whose rows are unknown here: the whole canvas counts as dirty for texture uploads.</summary>
    private void Touch()
    {
        _version++;
        _surface.MarkAll();
    }
    /// <summary>A change drawn straight into the canvas through a blitter, which records the rows it writes.</summary>
    private void TouchTracked() => _version++;

    // ── dirty rows for partial texture uploads (Texture.UpdateFrom) — one accumulator per consumer ──
    private int[] _dirtyT = Array.Empty<int>(), _dirtyB = Array.Empty<int>();

    /// <summary>Register a consumer of <see cref="TakeDirtyRows"/> (a texture kept in sync with this canvas). Its first
    /// call reports the whole canvas.</summary>
    public int RegisterDirtyConsumer()
    {
        FoldDirty();
        int n = _dirtyT.Length;
        Array.Resize(ref _dirtyT, n + 1);
        Array.Resize(ref _dirtyB, n + 1);
        _dirtyT[n] = 0;
        _dirtyB[n] = int.MaxValue;
        return n;
    }

    /// <summary>Rows [top, bottom) written since <paramref name="consumer"/> last asked (top == bottom: nothing). Rows
    /// are canvas rows, 0 = top.</summary>
    public (int top, int bottom) TakeDirtyRows(int consumer)
    {
        FoldDirty();
        int t = Math.Max(0, _dirtyT[consumer]), b = Math.Min(_h, _dirtyB[consumer]);
        _dirtyT[consumer] = int.MaxValue;
        _dirtyB[consumer] = int.MinValue;
        return b > t ? (t, b) : (0, 0);
    }

    private void FoldDirty()
    {
        var su = _surface;
        if (su.DirtyB <= su.DirtyT)
            return;
        for (int i = 0; i < _dirtyT.Length; i++)
        {
            if (su.DirtyT < _dirtyT[i])
                _dirtyT[i] = su.DirtyT;
            if (su.DirtyB > _dirtyB[i])
                _dirtyB[i] = su.DirtyB;
        }
        su.DirtyT = int.MaxValue;
        su.DirtyB = int.MinValue;
    }

    /// <summary>Straight-alpha RGBA8 of rows [top, bottom) written into <paramref name="dst"/> (a full-size image array).</summary>
    public void CopyRowsStraight(byte[] dst, int top, int bottom, bool flipRows = false)
    {
        int w = _w;
        CpuRead();   // [perf-canvas]
        var px = _surface.Px;
        for (int y = top; y < bottom; y++)
        {
            int si = y * w * 4, di = (flipRows ? _h - 1 - y : y) * w * 4;
            UnpremulRow(px.AsSpan(si, w * 4), dst.AsSpan(di, w * 4), w);   // [malleus-perf3] the same bytes (Canvas2D.Image.cs)
        }
    }
}

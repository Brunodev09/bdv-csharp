using System.Runtime.Intrinsics;
using System.Runtime.CompilerServices;

namespace BdvEngine.CanvasRaster;

/// <summary>Produces premultiplied float RGBA (0..1) for device pixels (Skia shader + paint-alpha + dither stages).</summary>
internal abstract class PaintShader
{
    /// <summary>Fill rgba[0..4·count) for pixels (x..x+count-1, y), sampling at pixel centres.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public abstract void Shade(int x, int y, int count, Span<float> rgba);

    /// <summary>Skia's 8×8 ordered dither (SkRasterPipeline 'dither' stage), rate 1/255, applied to premul rgb.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static float DitherValue(int x, int y)
    {
        uint X = (uint)x, Y = (uint)y ^ X;
        uint M = (Y & 1) << 5 | (X & 1) << 4 | (Y & 2) << 2 | (X & 2) << 1 | (Y & 4) >> 1 | (X & 4) >> 2;
        return (M * (2 / 128f) - 63 / 128f) * (1f / 255f);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    protected static void ApplyDither(int x, int y, int count, Span<float> rgba)
    {
        for (int i = 0; i < count; i++)
        {
            float d = DitherValue(x + i, y);
            int o = i * 4;
            float a = rgba[o + 3];
            rgba[o] = MathF.Max(0, MathF.Min(rgba[o] + d, a));
            rgba[o + 1] = MathF.Max(0, MathF.Min(rgba[o + 1] + d, a));
            rgba[o + 2] = MathF.Max(0, MathF.Min(rgba[o + 2] + d, a));
        }
    }
}

internal sealed class SolidShader : PaintShader
{
    private float _r, _g, _b, _a;
    public SolidShader(float r, float g, float b, float a)
    {
        _a = a;
        _r = r * a;
        _g = g * a;
        _b = b * a;
    }
    /// <summary>[malleus-perf2] Re-initialise (a canvas's reused solid shader).</summary>
    public SolidShader Init(float r, float g, float b, float a)
    {
        _a = a;
        _r = r * a;
        _g = g * a;
        _b = b * a;
        return this;
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void Shade(int x, int y, int count, Span<float> rgba)
    {
        for (int i = 0; i < count; i++)
        {
            int o = i * 4;
            rgba[o] = _r;
            rgba[o + 1] = _g;
            rgba[o + 2] = _b;
            rgba[o + 3] = _a;
        }
    }
}

internal enum GradientKind : byte
{
    Linear, Radial, Conic
}

/// <summary>Canvas gradients: unpremultiplied stop interpolation, pad tiling, premul, × paint alpha, dither.</summary>
internal sealed class GradientShader : PaintShader
{
    // [malleus-perf2] re-initialisable (Init): a canvas keeps one and repaints with it — a HUD canvas animated every frame built
    // a shader, its stop arrays and its scratch per fill. The arrays only grow; lengths are not meaningful, the counts are.
    private GradientKind _kind;
    private double _x0, _y0, _r0, _x1, _y1, _r1, _angle;
    private Affine _inv;      // device → gradient (user) space
    private float _alpha;
    private bool _dither, _opaque;
    // stops: ts[i] and per-interval f/b (Skia gradient ctx), colours unpremul float
    private float[] _ts = new float[8];
    private float[] _f = new float[28], _b = new float[28];   // 4 per interval
    private readonly float[] _c0 = new float[4], _cN = new float[4]; // before-first / after-last colours
    private int _intervals;
    [ThreadStatic] private static float[]? _tbuf;   // [perf-canvas] per thread: rows of one fill shade concurrently

    public GradientShader(GradientKind kind, double x0, double y0, double r0, double x1, double y1, double r1, double angle,
                          IReadOnlyList<(float t, float r, float g, float b, float a)> stops, in Affine deviceToUser, float alpha, bool dither)
        => Init(kind, x0, y0, r0, x1, y1, r1, angle, stops, deviceToUser, alpha, dither);

    public GradientShader Init(GradientKind kind, double x0, double y0, double r0, double x1, double y1, double r1, double angle,
                               IReadOnlyList<(float t, float r, float g, float b, float a)> stops, in Affine deviceToUser, float alpha, bool dither)
    {
        _kind = kind;
        _x0 = x0;
        _y0 = y0;
        _r0 = r0;
        _x1 = x1;
        _y1 = y1;
        _r1 = r1;
        _angle = angle;
        _inv = deviceToUser;
        _alpha = alpha;
        _dither = dither;
        _opaque = true;
        int n = stops.Count;
        for (int i = 0; i < n; i++)
        if (stops[i].a < 1)
            _opaque = false;
        // Build Skia-style intervals. stops are sorted; pad implicitly by clamping t to [0,1].
        if (_ts.Length < n)
        {
            _ts = new float[n];
            _f = new float[n * 4];
            _b = new float[n * 4];
        }
        _c0[0] = stops[0].r;
        _c0[1] = stops[0].g;
        _c0[2] = stops[0].b;
        _c0[3] = stops[0].a;
        _cN[0] = stops[n - 1].r;
        _cN[1] = stops[n - 1].g;
        _cN[2] = stops[n - 1].b;
        _cN[3] = stops[n - 1].a;
        int k = 0;
        for (int i = 0; i + 1 < n; i++)
        {
            var l = stops[i];
            var r = stops[i + 1];
            if (!(l.t < r.t))
                continue;
            float dt = r.t - l.t;
            float fr = (r.r - l.r) / dt, fg = (r.g - l.g) / dt, fb = (r.b - l.b) / dt, fa = (r.a - l.a) / dt;
            _ts[k] = l.t;
            int q = k * 4;
            _f[q] = fr;
            _f[q + 1] = fg;
            _f[q + 2] = fb;
            _f[q + 3] = fa;
            _b[q] = l.r - fr * l.t;
            _b[q + 1] = l.g - fg * l.t;
            _b[q + 2] = l.b - fb * l.t;
            _b[q + 3] = l.a - fa * l.t;
            k++;
        }
        _ts[k] = stops[n - 1].t;
        _intervals = k;
        return this;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void Shade(int x, int y, int count, Span<float> rgba)
    {
        var tb = _tbuf is { } t0 && t0.Length >= count ? t0 : _tbuf = new float[Math.Max(count, 1024)];
        double py = y + 0.5;
        for (int i = 0; i < count; i++)
        {
            double px = x + i + 0.5;
            double ux = _inv.A * px + _inv.C * py + _inv.E, uy = _inv.B * px + _inv.D * py + _inv.F;
            tb[i] = (float)ComputeT(ux, uy);
        }
        for (int i = 0; i < count; i++)
        {
            float tt = tb[i];
            int o = i * 4;
            if (float.IsNaN(tt))
            {
                rgba[o] = rgba[o + 1] = rgba[o + 2] = rgba[o + 3] = 0;
                continue;
            }
            tt = tt < 0 ? 0 : tt > 1 ? 1 : tt;
            float r, g, b, a;
            if (tt < _ts[0])
            {
                r = _c0[0];
                g = _c0[1];
                b = _c0[2];
                a = _c0[3];
            }
            else if (_intervals == 0 || tt >= _ts[_intervals])
            {
                r = _cN[0];
                g = _cN[1];
                b = _cN[2];
                a = _cN[3];
            }
            else
            {
                int k = 0;
                while (k + 1 < _intervals && tt >= _ts[k + 1])
                    k++;
                int q = k * 4;
                r = tt * _f[q] + _b[q];
                g = tt * _f[q + 1] + _b[q + 1];
                b = tt * _f[q + 2] + _b[q + 2];
                a = tt * _f[q + 3] + _b[q + 3];
            }
            if (!_opaque)
            {
                r *= a;
                g *= a;
                b *= a;
            }
            float al = _alpha;
            rgba[o] = r * al;
            rgba[o + 1] = g * al;
            rgba[o + 2] = b * al;
            rgba[o + 3] = a * al;
        }
        if (_dither)
            ApplyDither(x, y, count, rgba);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private double ComputeT(double ux, double uy)
    {
        switch (_kind)
        {
            case GradientKind.Linear:
                {
                    double dx = _x1 - _x0, dy = _y1 - _y0, len2 = dx * dx + dy * dy;
                    if (len2 == 0)
                        return double.NaN;
                    return ((ux - _x0) * dx + (uy - _y0) * dy) / len2;
                }
            case GradientKind.Conic:
                {
                    double a = Math.Atan2(uy - _y0, ux - _x0) - _angle;
                    double t = a / (2 * Math.PI);
                    t -= Math.Floor(t);
                    return t;
                }
            default:
                return RadialT(ux, uy);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private double RadialT(double px, double py)
    {
        double cdx = _x1 - _x0, cdy = _y1 - _y0, dr = _r1 - _r0;
        double pdx = px - _x0, pdy = py - _y0;
        if (cdx == 0 && cdy == 0)
        {
            if (dr == 0)
                return double.NaN;
            double w0 = (Math.Sqrt(pdx * pdx + pdy * pdy) - _r0) / dr;
            return _r0 + w0 * dr >= 0 ? w0 : double.NaN;
        }
        double a = cdx * cdx + cdy * cdy - dr * dr;
        double b = pdx * cdx + pdy * cdy + _r0 * dr;
        double c = pdx * pdx + pdy * pdy - _r0 * _r0;
        if (Math.Abs(a) < 1e-12)
        {
            if (b == 0)
                return double.NaN;
            double w = c / (2 * b);
            return _r0 + w * dr >= 0 ? w : double.NaN;
        }
        double disc = b * b - a * c;
        if (disc < 0)
            return double.NaN;
        double sq = Math.Sqrt(disc);
        double w1 = (b + sq) / a, w2 = (b - sq) / a;
        double hi = Math.Max(w1, w2), lo = Math.Min(w1, w2);
        if (_r0 + hi * dr >= 0)
            return hi;
        if (_r0 + lo * dr >= 0)
            return lo;
        return double.NaN;
    }
}

internal enum SampleFilter : byte
{
    Nearest, Bilinear, Bicubic
}
internal enum TileMode : byte
{
    Clamp, Repeat, Decal
}

/// <summary>Samples a premultiplied RGBA8 image (patterns and drawImage) through an inverse device→image matrix.</summary>
internal sealed class ImageShader : PaintShader
{
    private readonly byte[] _px;
    private readonly int _w, _h;
    private readonly Affine _inv;
    private readonly SampleFilter _filter;
    private readonly TileMode _tx, _ty;
    private readonly float _alpha;
    // strict source-rect clamp (drawImage): texel range [sx0, sx1) × [sy0, sy1)
    private readonly int _sx0, _sy0, _sx1, _sy1;

    public ImageShader(byte[] premul, int w, int h, in Affine deviceToImage, SampleFilter filter, TileMode tx, TileMode ty, float alpha,
                       int sx0 = 0, int sy0 = 0, int sx1 = -1, int sy1 = -1)
    {
        _px = premul;
        _w = w;
        _h = h;
        _inv = deviceToImage;
        _filter = filter;
        _tx = tx;
        _ty = ty;
        _alpha = alpha;
        _sx0 = sx0;
        _sy0 = sy0;
        _sx1 = sx1 < 0 ? w : sx1;
        _sy1 = sy1 < 0 ? h : sy1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Tap(int ix, int iy, out int idx)
    {
        idx = 0;
        switch (_tx)
        {
            case TileMode.Repeat:
                ix %= _w;
                if (ix < 0)
                    ix += _w;
                break;
            case TileMode.Decal:
                if (ix < 0 || ix >= _w)
                    return false;
                break;
            default:
                ix = ix < _sx0 ? _sx0 : ix >= _sx1 ? _sx1 - 1 : ix;
                break;
        }
        switch (_ty)
        {
            case TileMode.Repeat:
                iy %= _h;
                if (iy < 0)
                    iy += _h;
                break;
            case TileMode.Decal:
                if (iy < 0 || iy >= _h)
                    return false;
                break;
            default:
                iy = iy < _sy0 ? _sy0 : iy >= _sy1 ? _sy1 - 1 : iy;
                break;
        }
        idx = (iy * _w + ix) * 4;
        return true;
    }

    private static float Mitchell(float x)
    {
        // B = C = 1/3
        const float B = 1f / 3, C = 1f / 3;
        x = MathF.Abs(x);
        if (x < 1)
            return ((12 - 9 * B - 6 * C) * x * x * x + (-18 + 12 * B + 6 * C) * x * x + (6 - 2 * B)) / 6;
        if (x < 2)
            return ((-B - 6 * C) * x * x * x + (6 * B + 30 * C) * x * x + (-12 * B - 48 * C) * x + (8 * B + 24 * C)) / 6;
        return 0;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void Shade(int x, int y, int count, Span<float> rgba)
    {
        // [wyrdmark-perf-ui] the bicubic ('high' smoothing, magnified drawImage) with clamped edges: the same arithmetic, without its
        // per-pixel overhead (see ShadeBicubicClamp)
        if (_filter == SampleFilter.Bicubic && _tx == TileMode.Clamp && _ty == TileMode.Clamp && Canvas2D.FastPaths)
        {
            ShadeBicubicClamp(x, y, count, rgba);
            return;
        }
        var t = Blend.ByteToFloat;
        double py = y + 0.5;
        for (int i = 0; i < count; i++)
        {
            double px = x + i + 0.5;
            float u = (float)(_inv.A * px + _inv.C * py + _inv.E), v = (float)(_inv.B * px + _inv.D * py + _inv.F);
            float r = 0, g = 0, b = 0, a = 0;
            if (_tx == TileMode.Clamp)
                u = Math.Clamp(u, _sx0 + (_filter == SampleFilter.Nearest ? 0 : 0.5f), _sx1 - (_filter == SampleFilter.Nearest ? 1e-4f : 0.5f));
            if (_ty == TileMode.Clamp)
                v = Math.Clamp(v, _sy0 + (_filter == SampleFilter.Nearest ? 0 : 0.5f), _sy1 - (_filter == SampleFilter.Nearest ? 1e-4f : 0.5f));
            switch (_filter)
            {
                case SampleFilter.Nearest:
                    if (Tap((int)MathF.Floor(u), (int)MathF.Floor(v), out int ni))
                    {
                        r = t[_px[ni]];
                        g = t[_px[ni + 1]];
                        b = t[_px[ni + 2]];
                        a = t[_px[ni + 3]];
                    }
                    break;
                case SampleFilter.Bilinear:
                    {
                        float fu = u - 0.5f, fv = v - 0.5f;
                        float x0f = MathF.Floor(fu), y0f = MathF.Floor(fv);
                        float fx = fu - x0f, fy = fv - y0f;
                        int x0 = (int)x0f, y0 = (int)y0f;
                        for (int k = 0; k < 4; k++)
                        {
                            int dx = k & 1, dy = k >> 1;
                            float wgt = (dx == 1 ? fx : 1 - fx) * (dy == 1 ? fy : 1 - fy);
                            if (wgt == 0)
                                continue;
                            if (!Tap(x0 + dx, y0 + dy, out int idx))
                                continue;
                            r += t[_px[idx]] * wgt;
                            g += t[_px[idx + 1]] * wgt;
                            b += t[_px[idx + 2]] * wgt;
                            a += t[_px[idx + 3]] * wgt;
                        }
                        break;
                    }
                default:
                    {
                        float fu = u - 0.5f, fv = v - 0.5f;
                        float x0f = MathF.Floor(fu), y0f = MathF.Floor(fv);
                        float fx = fu - x0f, fy = fv - y0f;
                        int x0 = (int)x0f, y0 = (int)y0f;
                        Span<float> wx = stackalloc float[4], wy = stackalloc float[4];
                        for (int k = 0; k < 4; k++)
                        {
                            wx[k] = Mitchell(fx - (k - 1));
                            wy[k] = Mitchell(fy - (k - 1));
                        }
                        for (int jy = 0; jy < 4; jy++)
                            for (int jx = 0; jx < 4; jx++)
                            {
                                float wgt = wx[jx] * wy[jy];
                                if (!Tap(x0 + jx - 1, y0 + jy - 1, out int idx))
                                    continue;
                                r += t[_px[idx]] * wgt;
                                g += t[_px[idx + 1]] * wgt;
                                b += t[_px[idx + 2]] * wgt;
                                a += t[_px[idx + 3]] * wgt;
                            }
                        a = Math.Clamp(a, 0, 1);
                        r = Math.Clamp(r, 0, a);
                        g = Math.Clamp(g, 0, a);
                        b = Math.Clamp(b, 0, a);
                        break;
                    }
            }
            int o = i * 4;
            float al = _alpha;
            rgba[o] = r * al;
            rgba[o + 1] = g * al;
            rgba[o + 2] = b * al;
            rgba[o + 3] = a * al;
        }
    }


    /// <summary>[wyrdmark-perf-ui] The bicubic (Mitchell, B = C = 1/3) sample with clamped tiling, bit-exact with the general loop
    /// above — the same expressions in the same order: the per-pixel u / v, the clamp, the floor, Mitchell's weights, and the 16 taps
    /// accumulated row by row as r += texel · (wx · wy). What it drops is overhead: the four channels accumulate in one SIMD vector
    /// (lane-wise IEEE mul + add = the scalar ops, no fused multiply-add), the clamped tap indices are precomputed per pixel instead of
    /// a tiling switch per tap, a row's vertical weights and rows are computed once when v does not depend on x (no rotation), and the
    /// 16 texels are reused while consecutive pixels fall in the same 4×4 neighbourhood (a magnified image: ~8 pixels per texel on
    /// the minimap) — 16 gathers per texel instead of per pixel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ShadeBicubicClamp(int x, int y, int count, Span<float> rgba)
    {
        var t = Blend.ByteToFloat;
        var src = _px;
        int w = _w;
        double py = y + 0.5;
        float ulo = _sx0 + 0.5f, uhi = _sx1 - 0.5f, vlo = _sy0 + 0.5f, vhi = _sy1 - 0.5f;
        int sxLast = _sx1 - 1, syLast = _sy1 - 1;
        Span<float> wx = stackalloc float[4], wy = stackalloc float[4];
        Span<int> rows = stackalloc int[4];
        Span<System.Runtime.Intrinsics.Vector128<float>> tex = stackalloc System.Runtime.Intrinsics.Vector128<float>[16];
        bool rowConst = _inv.B == 0;   // v = B·px + D·py + F does not change along the row (B·px = 0 for every pixel)
        int y0 = int.MinValue, x0Cached = int.MinValue, y0Cached = int.MinValue;
        if (rowConst)
        {
            double px0 = x + 0.5;
            float v = (float)(_inv.B * px0 + _inv.D * py + _inv.F);
            BicubicRow(v, vlo, vhi, syLast, wy, rows, out y0);
        }
        float al = _alpha;
        for (int i = 0; i < count; i++)
        {
            double px = x + i + 0.5;
            float u = (float)(_inv.A * px + _inv.C * py + _inv.E);
            if (!rowConst)
            {
                float v = (float)(_inv.B * px + _inv.D * py + _inv.F);
                BicubicRow(v, vlo, vhi, syLast, wy, rows, out y0);
            }
            u = Math.Clamp(u, ulo, uhi);
            float fu = u - 0.5f;
            float x0f = MathF.Floor(fu);
            float fx = fu - x0f;
            int x0 = (int)x0f;
            for (int k = 0; k < 4; k++)
                wx[k] = Mitchell(fx - (k - 1));
            if (x0 != x0Cached || y0 != y0Cached)
            {
                x0Cached = x0;
                y0Cached = y0;
                for (int jx = 0; jx < 4; jx++)
                {
                    int ix = x0 + jx - 1;
                    ix = ix < _sx0 ? _sx0 : ix >= _sx1 ? sxLast : ix;
                    for (int jy = 0; jy < 4; jy++)
                    {
                        int idx = (rows[jy] + ix) * 4;
                        tex[jy * 4 + jx] = System.Runtime.Intrinsics.Vector128.Create(t[src[idx]], t[src[idx + 1]], t[src[idx + 2]], t[src[idx + 3]]);
                    }
                }
            }
            var acc = System.Runtime.Intrinsics.Vector128<float>.Zero;
            for (int jy = 0; jy < 4; jy++)
            {
                float wyj = wy[jy];
                for (int jx = 0; jx < 4; jx++)
                    acc += tex[jy * 4 + jx] * (wx[jx] * wyj);
            }
            float r = acc.GetElement(0), g = acc.GetElement(1), b = acc.GetElement(2), a = acc.GetElement(3);
            a = Math.Clamp(a, 0, 1);
            r = Math.Clamp(r, 0, a);
            g = Math.Clamp(g, 0, a);
            b = Math.Clamp(b, 0, a);
            int o = i * 4;
            rgba[o] = r * al;
            rgba[o + 1] = g * al;
            rgba[o + 2] = b * al;
            rgba[o + 3] = a * al;
        }

        void BicubicRow(float v, float lo, float hi, int last, Span<float> wyv, Span<int> rowsv, out int y0v)
        {
            v = Math.Clamp(v, lo, hi);
            float fv = v - 0.5f;
            float y0f = MathF.Floor(fv);
            float fy = fv - y0f;
            y0v = (int)y0f;
            for (int k = 0; k < 4; k++)
                wyv[k] = Mitchell(fy - (k - 1));
            for (int jy = 0; jy < 4; jy++)
            {
                int iy = y0v + jy - 1;
                iy = iy < _sy0 ? _sy0 : iy >= _sy1 ? last : iy;
                rowsv[jy] = iy * w;
            }
        }
    }
}

namespace BdvEngine.CanvasRaster;

/// <summary>
/// Port of Skia's legacy bitmap sampler (SkBitmapProcState) that Chrome's software canvas uses for drawImage and
/// repeating patterns: fixed-point coordinates (inverse-mapped pixel centres, DDA along spans), clamp/repeat tiling,
/// nearest or bilinear filtering with 4-bit subpixel weights (Filter_32 maths), paint alpha via SkAlphaMulQ.
/// Produces premultiplied 8-bit colours (exposed as floats to the pipeline).
/// </summary>
internal sealed class LegacyImageShader : PaintShader
{
    private readonly byte[] _px;
    private readonly int _w, _h;
    private readonly bool _bilerp, _repeatX, _repeatY;
    private readonly int _alphaScale;          // SkAlpha255To256(paint alpha)
    private readonly float _ia, _ib, _ic, _id, _ie, _if;   // inverse matrix (float, like SkMatrix)
    private readonly int _sx0, _sy0;           // subset origin (strict src rect)
    private readonly int _sw, _sh;             // subset size

    public LegacyImageShader(byte[] premul, int w, int h, in Affine deviceToImage, bool bilerp, bool repeatX, bool repeatY, float alpha,
                             int sx0 = 0, int sy0 = 0, int sx1 = -1, int sy1 = -1)
    {
        _px = premul;
        _w = w;
        _h = h;
        _bilerp = bilerp;
        _repeatX = repeatX;
        _repeatY = repeatY;
        int a8 = (int)(alpha * 255 + 0.5f);
        _alphaScale = a8 + 1;
        _sx0 = sx0;
        _sy0 = sy0;
        _sw = (sx1 < 0 ? w : sx1) - sx0;
        _sh = (sy1 < 0 ? h : sy1) - sy0;
        // the subset becomes the bitmap: shift the inverse matrix into subset space
        var m = new Affine(1, 0, 0, 1, -sx0, -sy0).Multiply(deviceToImage);
        _ia = (float)m.A;
        _ib = (float)m.B;
        _ic = (float)m.C;
        _id = (float)m.D;
        _ie = (float)m.E;
        _if = (float)m.F;
        // repeat tiles work in normalised [0,1) image space (fInvMatrix.postIDiv(w, h))
        if (_repeatX)
        {
            _ia /= _sw;
            _ic /= _sw;
            _ie /= _sw;
        }
        if (_repeatY)
        {
            _ib /= _sh;
            _id /= _sh;
            _if /= _sh;
        }
    }

    private static long ToFrac(float v) => (long)((double)v * 4294967296.0);   // SkScalarToFractionalInt (32.32)

    private int Tile(int fx, bool repeat, int max)
        => repeat ? (int)(((uint)(fx & 0xFFFF) * (uint)(max + 1)) >> 16) : Math.Clamp(fx >> 16, 0, max);

    private int LowBits(int fx, bool repeat, int max)
        => repeat ? (int)((((uint)(fx & 0xFFFF) * (uint)(max + 1)) >> 12) & 0xF) : (fx >> 12) & 0xF;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void Shade(int x, int y, int count, Span<float> rgba)
    {
        var t = Blend.ByteToFloat;
        int maxX = _sw - 1, maxY = _sh - 1;
        int oneX = _repeatX ? (int)(65536L / _sw) : 65536, oneY = _repeatY ? (int)(65536L / _sh) : 65536;
        // SkBitmapProcStateAutoMapper: map the first pixel centre, bias by half a filter step (or 1 ulp for nearest)
        float px = x + 0.5f, py = y + 0.5f;
        float mx = _ia * px + _ic * py + _ie, my = _ib * px + _id * py + _if;
        long biasX = _bilerp ? (long)(oneX >> 1) << 16 : 1L << 16;
        long biasY = _bilerp ? (long)(oneY >> 1) << 16 : 1L << 16;
        long fx = ToFrac(mx) - biasX, fy = ToFrac(my) - biasY;
        long dxx = ToFrac(_ia), dxy = ToFrac(_ib);
        for (int i = 0; i < count; i++, fx += dxx, fy += dxy)
        {
            int fxi = (int)(fx >> 16), fyi = (int)(fy >> 16);   // SkFractionalIntToFixed
            int c0, c1, c2, c3;
            if (!_bilerp)
            {
                int ix = Tile(fxi, _repeatX, maxX) + _sx0, iy = Tile(fyi, _repeatY, maxY) + _sy0;
                int k = (iy * _w + ix) * 4;
                c0 = _px[k];
                c1 = _px[k + 1];
                c2 = _px[k + 2];
                c3 = _px[k + 3];
                if (_alphaScale < 256)
                {
                    c0 = (c0 * _alphaScale) >> 8;
                    c1 = (c1 * _alphaScale) >> 8;
                    c2 = (c2 * _alphaScale) >> 8;
                    c3 = (c3 * _alphaScale) >> 8;
                }
            }
            else
            {
                int x0 = Tile(fxi, _repeatX, maxX), x1 = Tile(fxi + oneX, _repeatX, maxX);
                int y0 = Tile(fyi, _repeatY, maxY), y1 = Tile(fyi + oneY, _repeatY, maxY);
                int subX = LowBits(fxi, _repeatX, maxX), subY = LowBits(fyi, _repeatY, maxY);
                int xy = subX * subY;
                int s00 = 256 - 16 * subY - 16 * subX + xy, s01 = 16 * subX - xy, s10 = 16 * subY - xy, s11 = xy;
                int r0 = ((y0 + _sy0) * _w + x0 + _sx0) * 4, r1 = ((y0 + _sy0) * _w + x1 + _sx0) * 4;
                int r2 = ((y1 + _sy0) * _w + x0 + _sx0) * 4, r3 = ((y1 + _sy0) * _w + x1 + _sx0) * 4;
                var p = _px;
                c0 = (p[r0] * s00 + p[r1] * s01 + p[r2] * s10 + p[r3] * s11) >> 8;
                c1 = (p[r0 + 1] * s00 + p[r1 + 1] * s01 + p[r2 + 1] * s10 + p[r3 + 1] * s11) >> 8;
                c2 = (p[r0 + 2] * s00 + p[r1 + 2] * s01 + p[r2 + 2] * s10 + p[r3 + 2] * s11) >> 8;
                c3 = (p[r0 + 3] * s00 + p[r1 + 3] * s01 + p[r2 + 3] * s10 + p[r3 + 3] * s11) >> 8;
                if (_alphaScale < 256)
                {
                    c0 = (c0 * _alphaScale) >> 8;
                    c1 = (c1 * _alphaScale) >> 8;
                    c2 = (c2 * _alphaScale) >> 8;
                    c3 = (c3 * _alphaScale) >> 8;
                }
            }
            int o = i * 4;
            rgba[o] = t[c0 & 255];
            rgba[o + 1] = t[c1 & 255];
            rgba[o + 2] = t[c2 & 255];
            rgba[o + 3] = t[c3 & 255];
        }
    }
}

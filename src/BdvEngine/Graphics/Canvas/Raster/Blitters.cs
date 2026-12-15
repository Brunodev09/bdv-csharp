using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace BdvEngine.CanvasRaster;

/// <summary>An anti-aliased clip: A8 coverage over its tight bounds [L,R)×[T,B); outside = 0. Immutable once built.</summary>
internal sealed class ClipMask
{
    public readonly int L, T, R, B;
    public readonly byte[] A;
    /// <summary>Has partial coverage (Skia SkAAClip; drawing through it uses forceRLE).</summary>
    public readonly bool AA;
    public ClipMask(int l, int t, int r, int b, byte[] a, bool aa)
    {
        L = l;
        T = t;
        R = r;
        B = b;
        A = a;
        AA = aa;
    }
    public int W => R - L;
    public bool IsEmpty => R <= L || B <= T;

    /// <summary>[perf-canvas] Every pixel inside the bounds is fully covered (a whole-pixel rectangle clip): the GPU raster
    /// clips with the rect alone.</summary>
    public bool IsSolidRect
    {
        get
        {
            if (_solid < 0)
            {
                bool solid = !AA;
                int n = (R - L) * (B - T);
                if (solid && n > 0)
                    solid = A.AsSpan(0, n).IndexOfAnyExcept((byte)255) < 0;
                _solid = solid ? 1 : 0;
            }
            return _solid == 1;
        }
    }
    private int _solid = -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Get(int x, int y)
        => (uint)(x - L) < (uint)(R - L) && (uint)(y - T) < (uint)(B - T) ? A[(y - T) * (R - L) + (x - L)] : 0;

    /// <summary>Offset such that A[Row(y) + x] is the coverage at (x, y), or <see cref="NoRow"/> outside the clip.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Row(int y) => (uint)(y - T) < (uint)(B - T) ? (y - T) * (R - L) - L : NoRow;
    public const int NoRow = int.MinValue;
}

/// <summary>A premultiplied RGBA8 pixel buffer (canvas backing store or a layer).</summary>
internal sealed class Surface
{
    public byte[] Px;
    public int W, H;
    /// <summary>Rows written since the canvas last collected them, [DirtyT, DirtyB) — partial texture uploads.</summary>
    public int DirtyT, DirtyB;
    public Surface(int w, int h)
    {
        W = w;
        H = h;
        Px = new byte[Math.Max(1, w * h * 4)];
        DirtyB = h;
    }
    public Surface(byte[] px, int w, int h)
    {
        Px = px;
        W = w;
        H = h;
        DirtyB = h;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void MarkRow(int y)
    {
        if (y < DirtyT)
            DirtyT = y;
        if (y >= DirtyB)
            DirtyB = y + 1;
    }
    public void MarkRows(int top, int bottom)
    {
        if (top < DirtyT)
            DirtyT = top;
        if (bottom > DirtyB)
            DirtyB = bottom;
    }
    public void MarkAll()
    {
        DirtyT = 0;
        DirtyB = H;
    }
}

/// <summary>
/// Skia's legacy SkARGB32_Blitter for a solid colour with source-over: integer premul colour, coverage scale
/// alpha+1 (SkAlphaMulQ), SkPMSrcOver = s + (d·(256 − sa)) >> 8. Chrome uses this for every solid fill/stroke.
/// </summary>
internal sealed class SolidSrcOverBlitter : Blitter
{
    private Surface _dst = null!;
    private ClipMask? _clip;
    private int _r, _g, _b, _a;

    // Chrome's GPU canvas (SetGpu): src·a + dst·(1 − a) in float per channel (premultiplied), rounded to nearest-even
    private bool _gpu;
    private float _gr, _gg, _gb, _ga;

    public SolidSrcOverBlitter SetGpu(Surface dst, ClipMask? clip, int r8, int g8, int b8, float alpha)
    {
        _dst = dst;
        _clip = clip;
        _gpu = true;
        _gr = r8 / 255f;
        _gg = g8 / 255f;
        _gb = b8 / 255f;
        _ga = Math.Clamp(alpha, 0f, 1f);
        _a = 0;
        _r = _g = _b = 0;   // (never an opaque run)
        return this;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PxGpu(byte[] px, int i, int coverage)
    {
        float a = coverage >= 255 ? _ga : _ga * (coverage / 255f), ia = 1f - a;
        px[i] = Unorm(_gr * a + px[i] / 255f * ia);
        px[i + 1] = Unorm(_gg * a + px[i + 1] / 255f * ia);
        px[i + 2] = Unorm(_gb * a + px[i + 2] / 255f * ia);
        px[i + 3] = Unorm(a + px[i + 3] / 255f * ia);
    }

    /// <summary>A float colour stored to an 8-bit target: round to nearest even of v·255.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte Unorm(float v) => (byte)Math.Round(Math.Clamp(v, 0f, 1f) * 255.0, MidpointRounding.ToEven);

    public SolidSrcOverBlitter Set(Surface dst, ClipMask? clip, int r8, int g8, int b8, int a8)
    {
        _dst = dst;
        _clip = clip;
        _a = a8;
        _gpu = false;
        _r = Blend.MulDiv255Round(r8, a8);
        _g = Blend.MulDiv255Round(g8, a8);
        _b = Blend.MulDiv255Round(b8, a8);
        if (a8 == 255)
        {
            _r = r8;
            _g = g8;
            _b = b8;
        }
        return this;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Px(byte[] px, int i, int alpha)
    {
        if (_gpu)
        {
            PxGpu(px, i, alpha);
            return;
        }
        int sr, sg, sb, sa;
        if (alpha >= 255)
        {
            if (_a == 255)
            {
                px[i] = (byte)_r;
                px[i + 1] = (byte)_g;
                px[i + 2] = (byte)_b;
                px[i + 3] = 255;
                return;
            }
            sr = _r;
            sg = _g;
            sb = _b;
            sa = _a;
        }
        else
        {
            int scale = alpha + 1;
            sr = (_r * scale) >> 8;
            sg = (_g * scale) >> 8;
            sb = (_b * scale) >> 8;
            sa = (_a * scale) >> 8;
        }
        int inv = 256 - sa;
        px[i] = (byte)(sr + ((px[i] * inv) >> 8));
        px[i + 1] = (byte)(sg + ((px[i + 1] * inv) >> 8));
        px[i + 2] = (byte)(sb + ((px[i + 2] * inv) >> 8));
        px[i + 3] = (byte)(sa + ((px[i + 3] * inv) >> 8));
    }

    public override bool ConcurrentRows => Canvas2D.FastPaths;
    public override void PrepareRows(int y0, int y1)
    {
        if (_clip != null)
        {
            y0 = Math.Max(y0, _clip.T);
            y1 = Math.Min(y1, _clip.B);
        }
        if (y1 > y0)
            _dst.MarkRows(y0, y1);
    }
    public override void BlitAntiRowConcurrent(int y, int x, int count, ReadOnlySpan<byte> alpha) => AntiRow(y, x, count, alpha, mark: false);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void BlitAntiRow(int y, int x, int count, ReadOnlySpan<byte> alpha) => AntiRow(y, x, count, alpha, mark: true);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void AntiRow(int y, int x, int count, ReadOnlySpan<byte> alpha, bool mark)
    {
        var px = _dst.Px;
        int row = y * _dst.W;
        var clip = _clip;
        int crow = 0;
        if (clip != null)
        {
            crow = clip.Row(y);
            if (crow == ClipMask.NoRow)
                return;
        }
        if (mark)
            _dst.MarkRow(y);
        for (int i = 0; i < count; i++)
        {
            int a = alpha[i];
            if (a == 0)
                continue;
            int p = row + x + i;
            if (clip != null)
            {
                int cx = x + i;
                if (cx < clip.L || cx >= clip.R)
                    continue;
                a = Blend.MulDiv255Round(a, clip.A[crow + cx]);
                if (a == 0)
                    continue;
            }
            Px(px, p * 4, a);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void BlitRun(int y, int x, int count, int alpha)
    {
        if (alpha <= 0)
            return;
        if (alpha > 255)
            alpha = 255;
        var px = _dst.Px;
        int row = y * _dst.W;
        var clip = _clip;
        int crow = 0;
        if (clip != null)
        {
            crow = clip.Row(y);
            if (crow == ClipMask.NoRow)
                return;
        }
        _dst.MarkRow(y);
        if (clip == null && alpha >= 255 && _a == 255 && count > 0)
        {
            // an opaque run (fillRect / clear): the colour itself, a word per pixel (same bytes as Px)
            uint word = (uint)_r | (uint)_g << 8 | (uint)_b << 16 | 0xFF000000u;
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(px.AsSpan((row + x) * 4, count * 4)).Fill(word);
            return;
        }
        for (int i = 0; i < count; i++)
        {
            int p = row + x + i, a = alpha;
            if (clip != null)
            {
                int cx = x + i;
                if (cx < clip.L || cx >= clip.R)
                    continue;
                a = Blend.MulDiv255Round(a, clip.A[crow + cx]);
                if (a == 0)
                    continue;
            }
            Px(px, p * 4, a);
        }
    }
}

/// <summary>Skia raster pipeline (highp float): shader → coverage → blend mode → store with rounding.</summary>
internal sealed class PipelineBlitter : Blitter
{
    private Surface _dst = null!;
    private ClipMask? _clip;
    private PaintShader _shader = null!;
    private BlendOp _op;
    private bool _covAsAlpha;
    private float[] _buf = new float[256];

    private bool _gpuStore;

    public PipelineBlitter Set(Surface dst, ClipMask? clip, PaintShader shader, BlendOp op, bool gpuStore = false)
    {
        _dst = dst;
        _clip = clip;
        _shader = shader;
        _op = op;
        _covAsAlpha = Blend.CoverageAsAlpha(op);
        _gpuStore = gpuStore;
        return this;
    }

    /// <summary>The 8-bit store: Skia's raster pipeline (v·255 + 0.5, truncated), or a GPU render target's (round to
    /// nearest even) for Chrome's accelerated canvas.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private byte Store(float v) => _gpuStore ? (byte)Math.Round(Math.Clamp(v, 0f, 1f) * 255.0, MidpointRounding.ToEven) : Blend.ToByte(v);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void Span(int y, int x, int count, ReadOnlySpan<byte> alpha, int constAlpha)
    {
        if (_clip != null && _clip.Row(y) == ClipMask.NoRow)
            return;
        _dst.MarkRow(y);
        if (_buf.Length < count * 4)
            _buf = new float[Math.Max(count * 4, _buf.Length * 2)];
        SpanInto(_buf, y, x, count, alpha, constAlpha);
    }

    /// <summary>[perf-canvas] Shaders that keep no per-call state (or only per-thread scratch): rows can shade concurrently.</summary>
    private bool ShaderConcurrent => _shader is ImageShader or LegacyImageShader or SolidShader or GradientShader;
    public override bool ConcurrentRows => Canvas2D.FastPaths && ShaderConcurrent;
    public override void PrepareRows(int y0, int y1)
    {
        if (_clip != null)
        {
            y0 = Math.Max(y0, _clip.T);
            y1 = Math.Min(y1, _clip.B);
        }
        if (y1 > y0)
            _dst.MarkRows(y0, y1);
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void BlitAntiRowConcurrent(int y, int x, int count, ReadOnlySpan<byte> alpha)
    {
        if (_clip != null && _clip.Row(y) == ClipMask.NoRow)
            return;
        var buf = _rowBuf is { } b && b.Length >= count * 4 ? b : _rowBuf = new float[Math.Max(count * 4, 4096)];
        SpanInto(buf, y, x, count, alpha, 0);
    }

    /// <summary>[wyrdmark-perf-ui] A rectangle of full coverage (an unrotated drawImage / pattern fill: Scan.FillRectNoAA): the rows
    /// are independent — each pixel is shaded and blended once, from its own texels and its own destination pixel — so a large one
    /// through an <see cref="ImageShader"/> or <see cref="LegacyImageShader"/> (immutable: safe on several threads) is shaded
    /// row-parallel, every row by the
    /// same code and in the same order as the serial loop — the same 1024-pixel spans from the same x, so a shader that steps along
    /// a span (the legacy sampler's fixed point) sees the same starts — the same bytes; its rows are marked once.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void BlitRect(int x, int y, int w, int h)
    {
        if (!Canvas2D.FastPaths || !ShaderConcurrent || h < 16 || (long)w * h < 32768)
        {
            base.BlitRect(x, y, w, h);
            return;
        }
        int y0 = y, y1 = y + h;
        if (_clip != null)
        {
            y0 = Math.Max(y0, _clip.T);
            y1 = Math.Min(y1, _clip.B);
        }
        if (y1 <= y0)
            return;
        _dst.MarkRows(y0, y1);
        int chunks = Math.Min(Environment.ProcessorCount, (y1 - y0 + 7) / 8);
        _rx = x;
        _rw = w;
        _ry0 = y0;
        _ry1 = y1;
        _rchunks = chunks;
        Parallel.For(0, chunks, _rowChunk ??= RowChunk);
    }
    private int _rx, _rw, _ry0, _ry1, _rchunks;
    private Action<int>? _rowChunk;
    [ThreadStatic] private static float[]? _rowBuf;
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void RowChunk(int c)
    {
        int need = Math.Min(_rw, 1024) * 4;
        var buf = _rowBuf is { } b && b.Length >= need ? b : _rowBuf = new float[need];
        int ra = _ry0 + (int)((long)(_ry1 - _ry0) * c / _rchunks), rb = _ry0 + (int)((long)(_ry1 - _ry0) * (c + 1) / _rchunks);
        for (int yy = ra; yy < rb; yy++)
            for (int xx = _rx, left = _rw; left > 0;)
            {
                int n = Math.Min(left, 1024);   // BlitRun's chunks
                SpanInto(buf, yy, xx, n, default, 255);
                xx += n;
                left -= n;
            }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private void SpanInto(float[] buf, int y, int x, int count, ReadOnlySpan<byte> alpha, int constAlpha)
    {
        int crow = 0;
        if (_clip != null)
        {
            crow = _clip.Row(y);
            if (crow == ClipMask.NoRow)
                return;
        }
        var src = buf.AsSpan(0, count * 4);
        _shader.Shade(x, y, count, src);
        var px = _dst.Px;
        var t = Blend.ByteToFloat;
        int row = y * _dst.W;
        var clip = _clip;
        bool srcOver = _op == BlendOp.SourceOver;
        // [perf-canvas] source-over / lighter without a clip mask: the four channels of a pixel as one vector (the same float
        // operations in the same order as below: the same bytes — tools/check_canvas_fast.cs)
        if (clip == null && !_gpuStore && (srcOver || _op == BlendOp.Lighter) && Canvas2D.FastPaths && System.Runtime.Intrinsics.Vector128.IsHardwareAccelerated)
        {
            SpanVec(src, px, row + x, count, alpha, constAlpha, srcOver);
            return;
        }
        for (int i = 0; i < count; i++)
        {
            int a8 = alpha.IsEmpty ? constAlpha : alpha[i];
            if (a8 == 0)
                continue;
            int p = row + x + i;
            if (clip != null)
            {
                int cx = x + i;
                if (cx < clip.L || cx >= clip.R)
                    continue;
                a8 = Blend.MulDiv255Round(a8, clip.A[crow + cx]);
                if (a8 == 0)
                    continue;
            }
            int pi = p * 4, o = i * 4;
            float r = src[o], g = src[o + 1], b = src[o + 2], a = src[o + 3];
            if (srcOver && a8 >= 255)
            {
                // source-over at full coverage: an opaque source replaces the pixel, a transparent one leaves it
                // (exactly what the blend computes: s + d·(1 − 1) / 0 + d·1)
                if (a >= 1f)
                {
                    px[pi] = Store(r);
                    px[pi + 1] = Store(g);
                    px[pi + 2] = Store(b);
                    px[pi + 3] = 255;
                    continue;
                }
                if (a <= 0f && r <= 0f && g <= 0f && b <= 0f)
                    continue;
            }
            float dr = t[px[pi]], dg = t[px[pi + 1]], db = t[px[pi + 2]], da = t[px[pi + 3]];
            if (a8 >= 255)
            {
                Blend.Apply(_op, ref r, ref g, ref b, ref a, dr, dg, db, da);
            }
            else
            {
                float c = a8 * (1f / 255f);
                if (_covAsAlpha)
                {
                    r *= c;
                    g *= c;
                    b *= c;
                    a *= c;
                    Blend.Apply(_op, ref r, ref g, ref b, ref a, dr, dg, db, da);
                }
                else
                {
                    Blend.Apply(_op, ref r, ref g, ref b, ref a, dr, dg, db, da);
                    r = dr + (r - dr) * c;
                    g = dg + (g - dg) * c;
                    b = db + (b - db) * c;
                    a = da + (a - da) * c;
                }
            }
            px[pi] = Store(r);
            px[pi + 1] = Store(g);
            px[pi + 2] = Store(b);
            px[pi + 3] = Store(a);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static void SpanVec(Span<float> src, byte[] px, int p0, int count, ReadOnlySpan<byte> alpha, int constAlpha, bool srcOver)
    {
        var one = System.Runtime.Intrinsics.Vector128.Create(1f);
        var zero = System.Runtime.Intrinsics.Vector128<float>.Zero;
        var k255 = System.Runtime.Intrinsics.Vector128.Create(255f);
        var half = System.Runtime.Intrinsics.Vector128.Create(0.5f);
        var inv255 = System.Runtime.Intrinsics.Vector128.Create(1f / 255f);
        ref float s0 = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(src);
        ref byte d0 = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(px);
        for (int i = 0; i < count; i++)
        {
            int a8 = alpha.IsEmpty ? constAlpha : alpha[i];
            if (a8 == 0)
                continue;
            int pi = (p0 + i) * 4;
            var s = System.Runtime.Intrinsics.Vector128.LoadUnsafe(ref s0, (nuint)(i * 4));
            float a = s.GetElement(3);
            if (srcOver && a8 >= 255)
            {
                if (a >= 1f)
                {
                    StoreVec(ref Unsafe.Add(ref d0, pi), s, one, zero, k255, half);
                    continue;
                }
                if (a <= 0f && s.GetElement(0) <= 0f && s.GetElement(1) <= 0f && s.GetElement(2) <= 0f)
                    continue;
            }
            uint dw = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref d0, pi));
            var d = System.Runtime.Intrinsics.Vector128.Create((float)(dw & 255), (float)((dw >> 8) & 255), (float)((dw >> 16) & 255), (float)(dw >> 24)) * inv255;
            if (a8 < 255)
            {
                float c = a8 * (1f / 255f);
                s *= System.Runtime.Intrinsics.Vector128.Create(c);
                a = s.GetElement(3);
            }
            var r = srcOver ? s + d * System.Runtime.Intrinsics.Vector128.Create(1f - a) : System.Runtime.Intrinsics.Vector128.Min(s + d, one);
            StoreVec(ref Unsafe.Add(ref d0, pi), r, one, zero, k255, half);
        }
    }

    /// <summary>Blend.ToByte on four channels: clamp to [0, 1], × 255 + ½, truncated.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreVec(ref byte dst, System.Runtime.Intrinsics.Vector128<float> v, System.Runtime.Intrinsics.Vector128<float> one,
                                 System.Runtime.Intrinsics.Vector128<float> zero, System.Runtime.Intrinsics.Vector128<float> k255, System.Runtime.Intrinsics.Vector128<float> half)
    {
        var q = System.Runtime.Intrinsics.Vector128.ConvertToInt32(System.Runtime.Intrinsics.Vector128.Max(System.Runtime.Intrinsics.Vector128.Min(v, one), zero) * k255 + half);
        uint w = (uint)(byte)q.GetElement(0) | (uint)(byte)q.GetElement(1) << 8 | (uint)(byte)q.GetElement(2) << 16 | (uint)(byte)q.GetElement(3) << 24;
        Unsafe.WriteUnaligned(ref dst, w);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void BlitAntiRow(int y, int x, int count, ReadOnlySpan<byte> alpha) => Span(y, x, count, alpha, 0);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public override void BlitRun(int y, int x, int count, int alpha)
    {
        if (alpha <= 0)
            return;
        // chunk long runs so the shader buffer stays small
        while (count > 0)
        {
            int n = Math.Min(count, 1024);
            Span(y, x, n, default, Math.Min(alpha, 255));
            x += n;
            count -= n;
        }
    }
}

/// <summary>Accumulates coverage into an A8 mask (clip paths, shadow masks).</summary>
internal sealed class MaskBlitter : Blitter
{
    public byte[] Mask = Array.Empty<byte>();
    /// <summary>Region covered by <see cref="Mask"/>: [X0, X0+W)×[Y0, Y0+H).</summary>
    public int X0, Y0, W, H;

    public override void BlitAntiRow(int y, int x, int count, ReadOnlySpan<byte> alpha)
    {
        if ((uint)(y - Y0) >= (uint)H)
            return;
        int row = (y - Y0) * W - X0;
        for (int i = 0; i < count; i++)
        {
            int a = alpha[i];
            int cx = x + i;
            if (a == 0 || (uint)(cx - X0) >= (uint)W)
                continue;
            int v = Mask[row + cx] + a;
            Mask[row + cx] = (byte)(v > 255 ? 255 : v);
        }
    }

    public override void BlitRun(int y, int x, int count, int alpha)
    {
        if (alpha <= 0 || (uint)(y - Y0) >= (uint)H)
            return;
        int row = (y - Y0) * W - X0;
        for (int i = 0; i < count; i++)
        {
            int cx = x + i;
            if ((uint)(cx - X0) >= (uint)W)
                continue;
            int v = Mask[row + cx] + alpha;
            Mask[row + cx] = (byte)(v > 255 ? 255 : v);
        }
    }
}

internal static class Compositor
{
    /// <summary>Composite a premultiplied layer onto <paramref name="dst"/> with a blend op through an optional clip mask.
    /// Covers [x0,x1)×[y0,y1) (the whole canvas for unbounded ops). The layer is canvas-sized.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public static void CompositeLayer(Surface dst, byte[] layer, BlendOp op, float alpha, ClipMask? clip, int x0, int y0, int x1, int y1)
        => CompositeLayer(dst, layer, dst.W, 0, 0, op, alpha, clip, x0, y0, x1, y1);
    /// <summary>Composite a layer whose pixel (x, y) of the canvas is <paramref name="layer"/>[(y + offY) · layerW + x + offX]
    /// (a cropped / margined layer) over the rect [x0, x1) × [y0, y1).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public static void CompositeLayer(Surface dst, byte[] layer, int layerW, int offX, int offY, BlendOp op, float alpha, ClipMask? clip, int x0, int y0, int x1, int y1)
    {
        var px = dst.Px;
        var t = Blend.ByteToFloat;
        bool cov = Blend.CoverageAsAlpha(op);
        int W = dst.W;
        bool srcOverFast = op == BlendOp.SourceOver && alpha >= 1f;
        if (clip != null)
        {
            x0 = Math.Max(x0, clip.L);
            y0 = Math.Max(y0, clip.T);
            x1 = Math.Min(x1, clip.R);
            y1 = Math.Min(y1, clip.B);
        }
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int p = y * W + x, pi = p * 4, li = ((y + offY) * layerW + x + offX) * 4;
                int c8 = clip == null ? 255 : clip.Get(x, y);
                if (c8 == 0)
                    continue;
                int la = layer[li + 3];
                if (srcOverFast && la == 0)
                    continue;
                float r = t[layer[li]] * alpha, g = t[layer[li + 1]] * alpha, b = t[layer[li + 2]] * alpha, a = t[la] * alpha;
                float dr = t[px[pi]], dg = t[px[pi + 1]], db = t[px[pi + 2]], da = t[px[pi + 3]];
                if (c8 >= 255)
                    Blend.Apply(op, ref r, ref g, ref b, ref a, dr, dg, db, da);
                else
                {
                    float c = c8 * (1f / 255f);
                    if (cov)
                    {
                        r *= c;
                        g *= c;
                        b *= c;
                        a *= c;
                        Blend.Apply(op, ref r, ref g, ref b, ref a, dr, dg, db, da);
                    }
                    else
                    {
                        Blend.Apply(op, ref r, ref g, ref b, ref a, dr, dg, db, da);
                        r = dr + (r - dr) * c;
                        g = dg + (g - dg) * c;
                        b = db + (b - db) * c;
                        a = da + (a - da) * c;
                    }
                }
                px[pi] = Blend.ToByte(r);
                px[pi + 1] = Blend.ToByte(g);
                px[pi + 2] = Blend.ToByte(b);
                px[pi + 3] = Blend.ToByte(a);
            }
        }
    }
}

namespace BdvEngine.CanvasRaster;

/// <summary>
/// Receives coverage from the scan converters (Skia's SkBlitter interface). Alpha is 0..255 coverage; 255 = full.
/// Implementations blend a paint into a premultiplied RGBA8 target.
/// </summary>
internal abstract class Blitter
{
    /// <summary>Per-pixel coverage for <paramref name="count"/> pixels starting at (x, y); zero entries are skipped.</summary>
    public abstract void BlitAntiRow(int y, int x, int count, ReadOnlySpan<byte> alpha);

    /// <summary>One run of constant coverage.</summary>
    public abstract void BlitRun(int y, int x, int count, int alpha);

    public virtual void BlitV(int x, int y, int height, int alpha)
    {
        if (alpha <= 0)
            return;
        for (int i = 0; i < height; i++)
            BlitRun(y + i, x, 1, alpha);
    }

    public virtual void BlitRect(int x, int y, int w, int h)
    {
        for (int i = 0; i < h; i++)
            BlitRun(y + i, x, w, 255);
    }

    /// <summary>[perf-canvas] Different rows may be blitted at the same time through <see cref="BlitAntiRowConcurrent"/>
    /// (after <see cref="PrepareRows"/>): every pixel is computed from its own coverage, paint and destination only, so the
    /// bytes are the same as one row after another. The AAA rasteriser blits a large shape's rows in parallel then.</summary>
    public virtual bool ConcurrentRows => false;
    /// <summary>[perf-canvas] Before concurrent rows in [y0, y1): bookkeeping that is not thread-safe (dirty rows).</summary>
    public virtual void PrepareRows(int y0, int y1)
    {
    }
    /// <summary>[perf-canvas] <see cref="BlitAntiRow"/> safe to call for different rows on different threads.</summary>
    public virtual void BlitAntiRowConcurrent(int y, int x, int count, ReadOnlySpan<byte> alpha) => BlitAntiRow(y, x, count, alpha);

    public void BlitAntiH2(int x, int y, int a0, int a1)
    {
        if (a0 > 0)
            BlitRun(y, x, 1, a0);
        if (a1 > 0)
            BlitRun(y, x + 1, 1, a1);
    }

    public void BlitAntiV2(int x, int y, int a0, int a1)
    {
        if (a0 > 0)
            BlitRun(y, x, 1, a0);
        if (a1 > 0)
            BlitRun(y + 1, x, 1, a1);
    }
}

/// <summary>Clips to [0,w)×[0,h) (and optionally a rect) before forwarding — Skia's SkRectClipBlitter.</summary>
internal sealed class RectClipBlitter : Blitter
{
    public Blitter Inner = null!;
    public int L, T, R, B;

    public RectClipBlitter Set(Blitter inner, int l, int t, int r, int b)
    {
        Inner = inner;
        L = l;
        T = t;
        R = r;
        B = b;
        return this;
    }

    public override void BlitAntiRow(int y, int x, int count, ReadOnlySpan<byte> alpha)
    {
        if (y < T || y >= B)
            return;
        int x0 = Math.Max(x, L), x1 = Math.Min(x + count, R);
        if (x0 >= x1)
            return;
        Inner.BlitAntiRow(y, x0, x1 - x0, alpha.Slice(x0 - x, x1 - x0));
    }

    public override void BlitRun(int y, int x, int count, int alpha)
    {
        if (y < T || y >= B || alpha <= 0)
            return;
        int x0 = Math.Max(x, L), x1 = Math.Min(x + count, R);
        if (x0 >= x1)
            return;
        Inner.BlitRun(y, x0, x1 - x0, alpha);
    }
}

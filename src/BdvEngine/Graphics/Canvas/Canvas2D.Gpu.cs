using System.Runtime.CompilerServices;
using BdvEngine.CanvasRaster;

namespace BdvEngine;

// [perf-canvas] GPU raster for Canvas2D (Chrome's accelerated 2D canvas) — the Canvas2D side: when to switch a canvas to the GPU,
// which draws go there, and the CPU ↔ GPU sync around everything else. The GPU side is Gpu/CanvasGpu.cs.
public sealed partial class Canvas2D
{
    internal CanvasGpu? _gpu;
    private bool? _accelerated;
    private bool _gpuRefused;
    private int _domLastVersion = int.MinValue, _domChangedFrames;
    private long _domLastTick;
    private int _fallbackFrames, _fallbackWindow, _fallbackRun;
    private int _logFrames, _logDraws, _logFb, _logRb; private double _logMs; private bool _loggedOff;

    /// <summary>GPU raster for canvases the DOM shows (Chrome's accelerated canvas): <c>null</c> (default) = automatic — a
    /// canvas of at least <see cref="GpuMinArea"/> pixels that is redrawn frame after frame (and did not ask for
    /// <c>willReadFrequently</c>) moves to the GPU; <c>true</c> = as soon as the DOM shows it; <c>false</c> = never (the CPU
    /// raster, Chrome's software canvas arithmetic). Drawing calls the GPU path does not cover (shadows, filters,
    /// unbounded composite modes, patterns, medium / high smoothing, AA clips) run on the CPU after a
    /// readback; a canvas that keeps doing that goes back to the CPU for good (Chrome's readback heuristic).</summary>
    public bool? Accelerated
    {
        get => _accelerated;
        set
        {
            _accelerated = value;
            if (value == false && _gpu is { Active: true } g)
            {
                g.Deactivate();
                _version++;
            }
            if (value == true)
                _gpuRefused = false;
        }
    }

    /// <summary>True while this canvas draws on the GPU.</summary>
    public bool IsGpuRaster => _gpu is { Active: true };

    /// <summary>Process-wide switch of the GPU raster (env <c>BDV_CANVAS_GPURASTER=0</c> turns it off: every canvas on the CPU).</summary>
    public static bool GpuRasterEnabled = Environment.GetEnvironmentVariable("BDV_CANVAS_GPURASTER") != "0";
    /// <summary>[underhock] The modes blended over a copy of the canvas (multiply, screen, overlay … luminosity) draw on the GPU
    /// too (env <c>BDV_CANVAS_GPUBLEND=0</c>: they fall back to the CPU raster, as before 2026-12-24).</summary>
    public static bool GpuBlendModes = Environment.GetEnvironmentVariable("BDV_CANVAS_GPUBLEND") != "0";
    private bool _willReadFrequently;
    /// <summary>The smallest canvas (pixels) the automatic mode moves to the GPU (Chrome accelerates canvases of 128×129 and up;
    /// small canvases are cheaper on the CPU here, where a GPU canvas costs a render pass of its own).</summary>
    public static int GpuMinArea = 256 * 256;
    /// <summary>A GPU-mode canvas the DOM has not painted for this long (ms: removed, hidden) draws on the CPU again.</summary>
    public static int GpuIdleMs = 1500;
    /// <summary>Env <c>BDV_CANVAS_GPU_LOG=1</c>: log switches and per-second GPU canvas counters.</summary>
    private static readonly bool GpuLog = Environment.GetEnvironmentVariable("BDV_CANVAS_GPU_LOG") == "1";

    /// <summary>The backing store as it is now (no sync) — the GPU side reads / writes it during a sync.</summary>
    internal byte[] SurfacePx => _surface.Px;
    /// <summary>The current pixels of this canvas as a drawImage source (synced from the GPU first when it draws there).</summary>
    internal byte[] SurfacePxForUpload()
    {
        CpuRead();
        return _surface.Px;
    }

    /// <summary>Before reading the CPU pixels.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CpuRead()
    {
        if (_gpu != null && !_gpu.CpuValid)
            GpuToCpu();
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GpuToCpu()
    {
        _gpu!.EnsureCpu();
        _surface.MarkAll();
    }

    /// <summary>Before writing the CPU pixels (a draw the GPU path does not take, putImageData, direct access).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CpuWrite()
    {
        if (_gpu != null && (_gpu.Active || !_gpu.CpuValid))
            GpuToCpuForWrite();
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void GpuToCpuForWrite()
    {
        bool hadGpu = !_gpu!.CpuValid;
        _gpu.BeginCpuWrite();
        if (hadGpu)
            _surface.MarkAll();
    }

    /// <summary>[dom] Every DOM frame for a canvas the DOM paints (render thread): decides the GPU mode, renders what was
    /// recorded. Returns the GPU surface to paint (null: the CPU pixels).</summary>
    internal ICanvasSurface? DomFrame()
    {
        _domLastTick = Environment.TickCount64;
        if (_version != _domLastVersion)
        {
            _domChangedFrames++;
            _domLastVersion = _version;
        }
        else
            _domChangedFrames = 0;
        if (_gpu is { Active: true } g)
        {
            // Chrome's heuristic: a canvas read back again and again is better off in software
            if (g.FrameFallbacks > 0)
            {
                _fallbackFrames++;
                _fallbackRun++;
            }
            else
                _fallbackRun = 0;
            if (++_fallbackWindow >= 120)
            {
                _fallbackWindow = 0;
                _fallbackFrames = 0;
            }
            // (a draw the GPU path does not take in 3 frames in a row — a shadowed stroke per frame — or in 24 of 120)
            if ((_fallbackFrames >= 24 || _fallbackRun >= 3) && _accelerated != true)
            {
                if (GpuLog)
                    Console.WriteLine($"[canvas2d gpu] {_w}x{_h}: back to the CPU (fell back in {_fallbackFrames} frames)");
                g.Deactivate();
                _gpuRefused = true;
                _version++;
                return null;
            }
            long t0 = GpuLog ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            ((ICanvasSurface)g).BeforePaint();
            if (GpuLog)
            {
                _logMs += System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                _logDraws += g.LastFlushDraws;
                _logFb += g.FrameFallbacks;
                _logRb += g.FrameReadbacks;
                if (++_logFrames == 120)
                {
                    Console.WriteLine($"[canvas2d gpu] {_w}x{_h}: per frame {_logDraws / 120.0:0.0} draws, flush {_logMs / 120:0.00} ms CPU, fallbacks {_logFb / 120.0:0.00}, readbacks {_logRb / 120.0:0.00}; totals uploads {CanvasGpu.Uploads} readbacks {CanvasGpu.Readbacks} flushes {CanvasGpu.Flushes}");
                    _logFrames = _logDraws = _logFb = _logRb = 0;
                    _logMs = 0;
                }
            }
            g.EndFrame();
            return g;
        }
        if (!ShouldAccelerate())
        {
            if (GpuLog && !_loggedOff)
            {
                _loggedOff = true;
                Console.WriteLine($"[canvas2d gpu] {_w}x{_h}: CPU (enabled {GpuRasterEnabled}, refused {_gpuRefused}, accelerated {_accelerated?.ToString() ?? "auto"}, gpu {Gfx.HasGpu}, changed frames {_domChangedFrames}, wrf {_willReadFrequently})");
            }
            return null;
        }
        _gpu ??= new CanvasGpu(this);
        _gpu.Activate();
        _fallbackFrames = _fallbackWindow = _fallbackRun = 0;
        if (GpuLog)
            Console.WriteLine($"[canvas2d gpu] {_w}x{_h}: GPU raster on");
        _version++;   // the element repaints, now from the GPU texture
        return null;
    }

    /// <summary>[underhock] <see cref="DomFrame"/> for a canvas shown in a scene (<see cref="CanvasComponent"/>): the surface to
    /// draw this frame, sampled linearly when <paramref name="smooth"/>, or null for the CPU pixels.</summary>
    internal ICanvasSurface? FrameSurface(bool smooth)
    {
        var surface = DomFrame();
        // the canvas pass leaves premultiplied blending behind (the page's); sprites blend straight alpha
        Gfx.Ctx.BlendFunc(Silk.NET.OpenGL.BlendingFactor.SrcAlpha, Silk.NET.OpenGL.BlendingFactor.OneMinusSrcAlpha);
        if (surface != null)
            _gpu!.Smooth = smooth;
        return surface;
    }

    /// <summary>[dom] The GPU surface the DOM paints instead of the CPU pixels (null: CPU).</summary>
    internal ICanvasSurface? GpuSurface => _gpu is { Active: true } g ? g : null;

    private bool ShouldAccelerate()
    {
        if (!GpuRasterEnabled || _gpuRefused || _accelerated == false || !Gfx.HasGpu || _w <= 0 || _h <= 0 || _w > 16384 || _h > 16384)
            return false;
        if (_accelerated == true)
            return true;
        // Chrome accelerates every page canvas that did not ask for willReadFrequently; here the ones that pay for it: large and
        // redrawn frame after frame (a static or small canvas costs less as a CPU raster uploaded once)
        return !_willReadFrequently && (long)_w * _h >= GpuMinArea && _domChangedFrames >= 3;
    }

    /// <summary>The GPU recorder when this draw can go to the GPU with the current state (no shadow / filter, a composite mode the
    /// GPU does, no clip or a whole-pixel rectangular one): the clip rect in <paramref name="clip"/>.</summary>
    private CanvasGpu? GpuFor(out (int l, int t, int r, int b) clip)
    {
        clip = default;
        var g = GpuActive();
        if (g == null)
            return null;
        var st = _s;
        if (ShadowActive || st.Filters != null || !CanvasGpu.CanBlend(st.Op))
            return null;
        return GpuClip(out clip) ? g : null;
    }

    /// <summary>The GPU recorder while it records on this thread (null: the CPU raster).</summary>
    private CanvasGpu? GpuActive()
    {
        var g = _gpu;
        if (g == null || !g.Active || !g.OnGlThread)
            return null;
        if (Environment.TickCount64 - _domLastTick > GpuIdleMs)
        {
            // the DOM stopped painting this canvas (removed, hidden): back to the CPU until it is shown again
            if (GpuLog)
                Console.WriteLine($"[canvas2d gpu] {_w}x{_h}: not painted any more, back to the CPU");
            g.Deactivate();
            _version++;
            return null;
        }
        return g;
    }

    /// <summary>The clip as a whole-pixel rect (no clip: the canvas); false = an anti-aliased / non-rectangular clip.</summary>
    private bool GpuClip(out (int l, int t, int r, int b) clip)
    {
        var c = _s.Clip;
        if (c == null)
        {
            clip = (0, 0, _w, _h);
            return true;
        }
        clip = (c.L, c.T, c.R, c.B);
        return c.IsSolidRect;
    }

    // ── drawImage ──────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>drawImage on the GPU (after the CPU path's clipping / matrix maths). False: take the CPU path.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool GpuImage(object image, double sx, double sy, double sw, double sh, double dx, double dy, double dw, double dh, in Affine imgToDev,
                          int bx0, int by0, int bx1, int by1, bool pipeline)
    {
        var g = GpuFor(out var clip);
        if (g == null)
            return false;
        var st = _s;
        // Chrome's medium / high quality (mips, bicubic) is the CPU's for now
        if (pipeline)
            return false;
        Texture? tex;
        int tw, th;
        switch (image)
        {
            case Canvas2D c when !ReferenceEquals(c, this):
                tex = g.SourceTexture(c, out tw, out th);
                break;
            // [dom] elements, three textures
            case ICanvasImageSource source when source.GpuSource(this) is { } sourceCanvas:
                tex = g.SourceTexture(sourceCanvas, out tw, out th);
                break;
            case RgbaImage ri:
                // an image is immutable: premultiplied and uploaded once
                tex = g.CachedTexture(ri, 0) ?? g.PixelsTexture(ri, Premultiply(ri.Pixels, ri.Width, ri.Height), ri.Width, ri.Height, 0);
                tw = ri.Width;
                th = ri.Height;
                break;
            default:
                return false;
        }
        if (tex == null)
            return false;
        var m = st.Dev;
        bool aa = !m.IsScaleTranslate || dw * Math.Abs(m.A) < 1 || dh * Math.Abs(m.D) < 1;
        bool nearest = !st.Smoothing;
        g.DrawImage(tex, tw, th, imgToDev, sx, sy, sx + sw, sy + sh, bx0, by0, bx1, by1, nearest, Alpha8(st.GlobalAlpha), st.Op, aa, clip.l, clip.t, clip.r, clip.b);
        TouchTracked();
        return true;
    }

    // ── fillRect / clearRect ────────────────────────────────────────────────────────────────────────────────────────

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool GpuFillRect(double x, double y, double w, double h)
    {
        var g = GpuFor(out var clip);
        if (g == null)
            return false;
        var st = _s;
        var style = st.Fill;
        if (style.Pattern != null)
            return false;
        var m = st.Dev;
        double x0 = Math.Min(x, x + w), x1 = Math.Max(x, x + w), y0 = Math.Min(y, y + h), y1 = Math.Max(y, y + h);
        if (style.Gradient is { } gr)
        {
            if (gr.Stops.Count == 0)
            {
                TouchTracked();
                return true;
            }
            if (gr.Stops.Count > CanvasGpu.MaxStops)
                return false;
            g.FillGradient(m, x0, y0, x1, y1, gr, (float)st.GlobalAlpha, st.Op, aa: true, clip.l, clip.t, clip.r, clip.b);
        }
        else
        {
            var c = style.Color;
            g.FillRect(m, x0, y0, x1, y1, c.R / 255f, c.G / 255f, c.B / 255f, c.A8 / 255f * (float)st.GlobalAlpha, st.Op, aa: true, clip.l, clip.t, clip.r, clip.b);
        }
        TouchTracked();
        return true;
    }

    /// <summary>clearRect on the GPU (it ignores alpha, composite mode, shadow and filter; the clip applies).</summary>
    private bool GpuClearRect(double x, double y, double w, double h)
    {
        var g = GpuActive();
        if (g == null || !GpuClip(out var clip))
            return false;
        double x0 = Math.Min(x, x + w), x1 = Math.Max(x, x + w), y0 = Math.Min(y, y + h), y1 = Math.Max(y, y + h);
        g.FillRect(_s.Dev, x0, y0, x1, y1, 0, 0, 0, 1, BlendOp.Clear, aa: true, clip.l, clip.t, clip.r, clip.b);
        TouchTracked();
        return true;
    }

    // ── paths and text: CPU coverage, GPU shading and blending ──────────────────────────────────────────────────────

    private byte[]? _gpuCov;          // canvas-sized coverage scratch (only the touched box is cleared after each use)
    private readonly CoverageBlitter _gpuCovBlitter = new();

    /// <summary>A filled / stroked path or text with a colour or gradient: the coverage is rasterised here (the CPU's exact AA
    /// edges), the paint is shaded and blended on the GPU through a coverage mask.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool GpuCoverage(RasterFn raster, CanvasStyle? style, int hairScale256)
    {
        if (style is null || style.Pattern != null)
            return false;
        bool shadow = ShadowActive;
        CanvasGpu? g;
        (int l, int t, int r, int b) clip;
        if (shadow)
        {
            // a shadowed colour fill (source-over): the shadow's mask is the shape's alpha at the shadow offset, blurred on the CPU
            // with the mask filter's kernel (what the CPU raster does), then shadow and shape are drawn on the GPU
            if (style.Gradient != null || _s.Op != BlendOp.SourceOver || _s.Filters != null)
                return false;
            g = GpuActive();
            if (g == null || !GpuClip(out clip))
                return false;
        }
        else
        {
            g = GpuFor(out clip);
            if (g == null)
                return false;
        }
        if (style.Gradient is { } gr0 && gr0.Stops.Count > CanvasGpu.MaxStops)
            return false;
        int n = _w * _h;
        if (_gpuCov == null || _gpuCov.Length < n)
            _gpuCov = new byte[n];
        var cb = _gpuCovBlitter;
        cb.Begin(_gpuCov, _w, _h);
        _scan.ClipL = clip.l;
        _scan.ClipT = clip.t;
        _scan.ClipR = clip.r;
        _scan.ClipB = clip.b;
        _scan.ForceRle = false;
        raster(cb, _scan, 0, 0);
        _scan.ClipL = _scan.ClipT = 0;
        _scan.ClipR = _scan.ClipB = int.MaxValue;
        TouchTracked();
        if (cb.Empty)
            return true;
        int mx = cb.X0, my = cb.Y0, mw = cb.X1 - cb.X0, mh = cb.Y1 - cb.Y0;
        var mask = _gpuMaskTmp.Length >= mw * mh ? _gpuMaskTmp : _gpuMaskTmp = new byte[Math.Max(mw * mh, _gpuMaskTmp.Length * 2)];
        for (int y = 0; y < mh; y++)
        {
            int si = (my + y) * _w + mx;
            Buffer.BlockCopy(_gpuCov, si, mask, y * mw, mw);
            Array.Clear(_gpuCov, si, mw);
        }
        var st = _s;
        float hair = hairScale256 >= 256 ? 1f : hairScale256 / 256f;
        if (shadow && !GpuShadow(g, raster, style.Color, hairScale256, clip))
            return false;
        bool ok;
        if (style.Gradient is { } gr)
            ok = g.FillMask(mask.AsSpan(0, mw * mh), mx, my, mw, mh, 0, 0, 0, 0, st.Op, gr, st.Dev, (float)st.GlobalAlpha * hair, clip.l, clip.t, clip.r, clip.b);
        else
        {
            var c = style.Color;
            ok = g.FillMask(mask.AsSpan(0, mw * mh), mx, my, mw, mh, c.R / 255f, c.G / 255f, c.B / 255f, c.A8 / 255f * (float)st.GlobalAlpha * hair, st.Op, null, st.Dev, 0,
                            clip.l, clip.t, clip.r, clip.b);
        }
        // false: a mask larger than the atlas — the CPU raster (the coverage is recomputed there)
        return ok;
    }
    private byte[] _gpuMaskTmp = Array.Empty<byte>();
    private byte[] _gpuShadowTmp = Array.Empty<byte>();

    /// <summary>The shadow of a colour fill on the GPU (before the fill itself): the shape rasterised at the shadow offset, its
    /// alpha as the CPU's shadow layer holds it, blurred (σ = shadowBlur / 2, Skia's mask blur), drawn in the shadow colour.
    /// False: the shadow geometry is cut by the canvas edge (the CPU raster keeps a margin for it) — draw on the CPU.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private bool GpuShadow(CanvasGpu g, RasterFn raster, CssColor c, int hairScale256, (int l, int t, int r, int b) clip)
    {
        var st = _s;
        var cb = _gpuCovBlitter;
        cb.Begin(_gpuCov!, _w, _h);
        _scan.ClipL = 0;
        _scan.ClipT = 0;
        _scan.ClipR = _w;
        _scan.ClipB = _h;
        _scan.ForceRle = false;
        raster(cb, _scan, (float)st.ShadowOffsetX, (float)st.ShadowOffsetY);
        _scan.ClipL = _scan.ClipT = 0;
        _scan.ClipR = _scan.ClipB = int.MaxValue;
        if (cb.Empty)
            return true;
        int x0 = cb.X0, y0 = cb.Y0, x1 = cb.X1, y1 = cb.Y1;
        bool inside = x0 > 0 && y0 > 0 && x1 < _w && y1 < _h;
        double sigma = st.ShadowBlur / 2;
        int R = sigma > 0 ? Blur.Reach(sigma) + 1 : 0;
        int bx0 = Math.Max(0, x0 - R), by0 = Math.Max(0, y0 - R), bx1 = Math.Min(_w, x1 + R), by1 = Math.Min(_h, y1 + R);
        int bw = bx1 - bx0, bh = by1 - by0;
        if (inside)
        {
            if (_gpuShadowTmp.Length < bw * bh)
                _gpuShadowTmp = new byte[Math.Max(bw * bh, _gpuShadowTmp.Length * 2)];
            var plane = _gpuShadowTmp;
            Array.Clear(plane, 0, bw * bh);
            // the shadow layer's alpha: the colour's 8-bit alpha × globalAlpha (× hairline width) through Skia's coverage scaling
            int a8 = (int)(c.A8 * st.GlobalAlpha + 0.5);
            if (hairScale256 < 256)
                a8 = (a8 * hairScale256) >> 8;
            for (int y = y0; y < y1; y++)
            {
                int si = y * _w, di = (y - by0) * bw - bx0;
                for (int x = x0; x < x1; x++)
                {
                    int cov = _gpuCov![si + x];
                    if (cov == 0)
                        continue;
                    plane[di + x] = (byte)(cov >= 255 ? a8 : (a8 * (cov + 1)) >> 8);
                }
            }
            if (sigma > 0)
                Blur.BlurInPlace(plane, bw, bh, 1, sigma, sigma);
            inside = g.FillMask(plane.AsSpan(0, bw * bh), bx0, by0, bw, bh, st.ShadowColor.R / 255f, st.ShadowColor.G / 255f, st.ShadowColor.B / 255f,
                                st.ShadowColor.A8 / 255f, BlendOp.SourceOver, null, st.Dev, 0, clip.l, clip.t, clip.r, clip.b);
        }
        for (int y = y0; y < y1; y++)
            Array.Clear(_gpuCov!, y * _w + x0, x1 - x0);
        return inside;
    }

    /// <summary>Collects coverage into a canvas-sized A8 buffer and the box it touched.</summary>
    private sealed class CoverageBlitter : Blitter
    {
        private byte[] _m = null!;
        private int _w, _h;
        public int X0, Y0, X1, Y1;
        public bool Empty => X1 <= X0 || Y1 <= Y0;
        public void Begin(byte[] m, int w, int h)
        {
            _m = m;
            _w = w;
            _h = h;
            X0 = Y0 = int.MaxValue;
            X1 = Y1 = int.MinValue;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Box(int x0, int x1, int y)
        {
            if (x0 < X0)
                X0 = x0;
            if (x1 > X1)
                X1 = x1;
            if (y < Y0)
                Y0 = y;
            if (y + 1 > Y1)
                Y1 = y + 1;
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public override void BlitAntiRow(int y, int x, int count, ReadOnlySpan<byte> alpha)
        {
            if ((uint)y >= (uint)_h)
                return;
            int x0 = Math.Max(0, x), x1 = Math.Min(_w, x + count);
            if (x1 <= x0)
                return;
            int row = y * _w;
            int lo = int.MaxValue, hi = -1;
            for (int i = x0; i < x1; i++)
            {
                int a = alpha[i - x];
                if (a == 0)
                    continue;
                int v = _m[row + i] + a;
                _m[row + i] = (byte)(v > 255 ? 255 : v);
                if (i < lo)
                    lo = i;
                hi = i;
            }
            if (hi >= lo)
                Box(lo, hi + 1, y);
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public override void BlitRun(int y, int x, int count, int alpha)
        {
            if (alpha <= 0 || (uint)y >= (uint)_h)
                return;
            int x0 = Math.Max(0, x), x1 = Math.Min(_w, x + count);
            if (x1 <= x0)
                return;
            int row = y * _w;
            if (alpha >= 255)
                _m.AsSpan(row + x0, x1 - x0).Fill(255);
            else
            for (int i = x0; i < x1; i++)
            {
                int v = _m[row + i] + alpha;
                _m[row + i] = (byte)(v > 255 ? 255 : v);
            }
            Box(x0, x1, y);
        }
    }
}

using System.Runtime.InteropServices;
using Silk.NET.OpenGL;

namespace BdvEngine.CanvasRaster;

// [perf-canvas] The GPU-accelerated Canvas2D mode — Chrome's accelerated 2D canvas: a canvas that the DOM shows and that is
// redrawn every frame records its drawing commands (drawImage, fillRect with colours / gradients, clearRect, filled and
// stroked paths and text as coverage masks) as instanced quads, rendered on the GPU into an RGBA8 render texture that the DOM
// samples in paint order (no CPU raster, no upload). Everything else (shadows, filters, unbounded composite modes, patterns…)
// falls back to the CPU raster: the GPU target is read back first (and uploaded again before the next GPU draw) — what
// Chrome does with getImageData on an accelerated canvas; a canvas that keeps falling back goes back to the CPU for good.
// Docs: AGENTS.md "Canvas 2D" → "GPU raster"; gate: tools/check_canvas_gpu.cs.

/// <summary>The GPU side of one <see cref="Canvas2D"/> in GPU mode (see the file comment). Main (GL) thread only.</summary>
internal sealed class CanvasGpu : ICanvasSurface, IDisposable
{
    // ── instance layout (one quad per draw) ───────────────────────────────────────────────────────────────────────
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct Inst
    {
        public float X0, Y0, X1, Y1;          // a_rect: the drawn rect in local units
        public float A, B, C, D;              // a_m0: local → device, dev = (A·x + C·y + E, B·x + D·y + F)
        public float E, F, Kind, Flags;       // a_m1
        public float P0, P1, P2, P3;          // a_p: image 1/texW 1/texH slot - | linear x0 y0 x1 y1 | radial x0 y0 r0 - | conic x y angle -
        public float Q0, Q1, Q2, Q3;          // a_q: image subset (texels) | radial x1 y1 r1 -
        public float R, G, Bl, Al;            // a_col: solid premultiplied colour | image paint alpha (all four) | gradient alpha in Al
        public float K0, K1, K2, K3;          // a_clip: device clip rect l t r b
        public float S0, S1, S2, S3;          // a_g: gradient row, stop count, dither, - | mask: atlas x − device x, atlas y − device y
    }
    private const int InstFloats = 32, InstSize = InstFloats * 4;
    /// <summary>Gradients without the software canvas's 8×8 ordered dither: measured closer to Chrome's GPU canvas (gradient scene
    /// mean |Δ| 0.254 vs 0.294 dithered, tools/check_canvas_gpu.cs). Env <c>BDV_CANVAS_GPU_DITHER=1</c> dithers (A/B).</summary>
    internal static bool DitherGradients = Environment.GetEnvironmentVariable("BDV_CANVAS_GPU_DITHER") == "1";

    // kinds (paint)
    internal const int KSolid = 0, KImage = 1, KImageNearest = 2, KLinear = 3, KRadial = 4, KConic = 5;
    // flags (coverage)
    internal const int FAaRect = 1, FNoAaRect = 2, FMask = 4, FDither = 8, FOpaqueGrad = 16;

    private readonly Canvas2D _c;
    private RenderTexture? _rt;
    private RenderTexture? _backdrop;   // what is painted so far, for the modes blended in the shader
    private bool _smooth = true;
    private Inst[] _inst = new Inst[256];
    private int _n;
    private readonly List<Batch> _batches = new();
    private int _batchCount;
    private readonly int _thread;
    /// <summary>The target holds pixels newer than the CPU surface / the CPU surface holds pixels newer than the target.</summary>
    internal bool GpuValid, CpuValid = true;
    /// <summary>Recording on: the canvas draws on the GPU.</summary>
    internal bool Active;
    private bool _disposed;

    private sealed class Batch
    {
        public int Start, Count;
        public BlendOp Op;
        public readonly Texture?[] Slots = new Texture?[MaxSlots];
        public int SlotCount;
        public bool UsesMask, UsesStops;
    }
    private const int MaxSlots = 6;

    internal CanvasGpu(Canvas2D c)
    {
        _c = c;
        _thread = Environment.CurrentManagedThreadId;
    }

    internal bool OnGlThread => Environment.CurrentManagedThreadId == _thread;
    internal int PendingDraws => _n;
    internal RenderTexture? Target => _rt;

    // ── counters (BDV_CANVAS_GPU_LOG, the gate) ──
    internal static long DrawsRecorded, Flushes, Readbacks, Uploads, Fallbacks;
    internal int FrameReadbacks, FrameFallbacks, LastFlushDraws;

    // ══════════════════════════════════════════════════════════════════════════════════════════════════════════════
    //  Activation and CPU ↔ GPU sync
    // ══════════════════════════════════════════════════════════════════════════════════════════════════════════════

    /// <summary>Start drawing on the GPU (the CPU surface keeps the current pixels; they go up with the first GPU draw).</summary>
    internal void Activate()
    {
        Active = true;
        EnsureTarget();
    }

    private void EnsureTarget()
    {
        int w = Math.Max(1, _c.Width), h = Math.Max(1, _c.Height);
        if (_rt == null)
        {
            _rt = new RenderTexture("canvas2d:gpu", w, h, RenderTextureFormat.Rgba8, _smooth);
            GpuValid = false;
        }
        else if (_rt.Width != w || _rt.Height != h)
        {
            _rt.Resize(w, h);
            _backdrop?.Resize(w, h);
            GpuValid = false;
        }
    }

    /// <summary>The canvas was resized / reset: pending draws are dropped, the (cleared) CPU surface is current.</summary>
    internal void Reset()
    {
        _n = 0;
        _batchCount = 0;
        _maskUsedH = 0;
        _maskShelfX = _maskShelfY = _maskShelfH = 0;
        _stopRows = 0;
        if (_maskPx.Length > 0)
            Array.Clear(_maskPx);
        if (_c.Width > _maskW || _c.Height > _maskH)
        {
            _maskPx = Array.Empty<byte>();
            _maskW = _maskH = 0;
            _maskTex?.Dispose();
            _maskTex = null;
        }
        CpuValid = true;
        GpuValid = false;
        if (_rt != null && Active)
            EnsureTarget();
    }

    /// <summary>Before a GPU draw: the target must hold the current pixels.</summary>
    internal void EnsureGpu()
    {
        if (GpuValid)
            return;
        EnsureTarget();
        // the CPU surface (current) goes up into the target: row 0 = the top (TopDown)
        var px = _c.SurfacePx;
        _rt!.Texture.UpdateFrom(0, 0, _rt.Width, _rt.Height, px, _rt.Width, regenerateMipmaps: false);
        _rt.MarkChanged();
        GpuValid = true;
        Uploads++;
    }

    /// <summary>Before a CPU read: the CPU surface must hold the current pixels (pending draws rendered, read back).</summary>
    internal void EnsureCpu()
    {
        if (CpuValid)
            return;
        if (!OnGlThread)
        {
            if (!_warnedThread)
            {
                _warnedThread = true;
                Console.WriteLine("[canvas2d] a GPU-mode canvas was read on another thread: its pixels there are stale (GPU mode is for canvases drawn on the main thread)");
            }
            return;
        }
        Flush();
        ReadBack();
        CpuValid = true;
        Readbacks++;
        FrameReadbacks++;
    }
    private bool _warnedThread;

    /// <summary>Before a CPU write (a fallback draw, putImageData, direct pixel access): read back, then the target is stale.</summary>
    internal void BeginCpuWrite()
    {
        EnsureCpu();
        if (Active && _n == 0)
        {
            GpuValid = false;
        }
        else
        {
            Flush();
            GpuValid = false;
        }
        Fallbacks++;
        FrameFallbacks++;
    }

    private unsafe void ReadBack()
    {
        if (_rt == null || !GpuValid)
            return;
        var gl = Gfx.Ctx;
        var saved = PassState.Save(gl);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _rt.Fbo);
        var px = _c.SurfacePx;
        int w = Math.Min(_rt.Width, _c.Width), h = Math.Min(_rt.Height, _c.Height);
        if (w > 0 && h > 0)
        {
            gl.PixelStore(PixelStoreParameter.PackAlignment, 1);
            if (w == _c.Width)
            fixed (byte* p = px)
                gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);
            else
            {
                var tmp = new byte[w * h * 4];
                fixed (byte* p = tmp)
                    gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);
                for (int y = 0; y < h; y++)
                    System.Buffer.BlockCopy(tmp, y * w * 4, px, y * _c.Width * 4, w * 4);
            }
        }
        saved.Restore(gl);
    }

    /// <summary>Stop drawing on the GPU: the pixels come back to the CPU surface, the GPU objects are released.</summary>
    internal void Deactivate()
    {
        if (!Active && _rt == null)
            return;
        if (OnGlThread)
            EnsureCpu();
        Active = false;
        foreach (var s in _src.Values)
            s.Tex.Dispose();
        _src.Clear();
        _rt?.Dispose();
        _rt = null;
        _backdrop?.Dispose();
        _backdrop = null;
        _maskTex?.Dispose();
        _maskTex = null;
        _stopsTex?.Dispose();
        _stopsTex = null;
        GpuValid = false;
        CpuValid = true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        GC.SuppressFinalize(this);
        Deactivate();
    }

    // a canvas dropped while on the GPU: its GPU objects are released on the render thread (CollectGarbage, every DOM frame)
    private static readonly System.Collections.Concurrent.ConcurrentQueue<IDisposable> _garbage = new();
    ~CanvasGpu()
    {
        if (_rt != null)
            _garbage.Enqueue(_rt);
        if (_backdrop != null)
            _garbage.Enqueue(_backdrop);
        if (_maskTex != null)
            _garbage.Enqueue(_maskTex);
        if (_stopsTex != null)
            _garbage.Enqueue(_stopsTex);
        foreach (var s in _src.Values)
            _garbage.Enqueue(s.Tex);
    }
    internal static void CollectGarbage()
    {
        while (_garbage.TryDequeue(out var d))
        {
            try
            {
                d.Dispose();
            }
            catch { }
        }
    }

    // ══════════════════════════════════════════════════════════════════════════════════════════════════════════════
    //  What the DOM painter sees (ICanvasSurface)
    // ══════════════════════════════════════════════════════════════════════════════════════════════════════════════

    Texture? ICanvasSurface.SurfaceTexture(int canvasWidth, int canvasHeight, out float u1, out float v1)
    {
        u1 = v1 = 1;
        if (!Active || _rt == null)
            return null;
        if (!GpuValid)
            EnsureGpu();
        return _rt.Texture;
    }

    Canvas2D? ICanvasSurface.Snapshot(int canvasWidth, int canvasHeight)
    {
        EnsureCpu();
        return _c;
    }

    bool ICanvasSurface.TopDown => true;

    /// <summary>Every DOM frame before paint: render what was recorded, stamp the texture for cached layers.</summary>
    void ICanvasSurface.BeforePaint()
    {
        if (!Active)
            return;
        if (_n > 0)
            Flush();
        if (!GpuValid)
            EnsureGpu();
        if (_rt != null && _stampVersion != _rt.ContentVersion)
        {
            WebHooks.CanvasTextureChanged?.Invoke(_rt.Texture);
            _stampVersion = _rt.ContentVersion;
        }
    }
    private long _stampVersion = long.MinValue;

    // ══════════════════════════════════════════════════════════════════════════════════════════════════════════════
    //  Recording
    // ══════════════════════════════════════════════════════════════════════════════════════════════════════════════

    /// <summary>How the picture is sampled where it is shown: linearly (a page), or nearest (a pixel-art scene).</summary>
    internal bool Smooth
    {
        set
        {
            _smooth = value;
            if (_rt != null)
                _rt.Smooth = value;
        }
    }

    /// <summary>The composite modes drawn on the GPU: the ones its blender does exactly, and the ones the shader blends over a
    /// copy of what is painted (<see cref="NeedsBackdrop"/>). The unbounded modes (source-in, copy…) fall back.</summary>
    internal static bool CanBlend(BlendOp op) => op is BlendOp.SourceOver or BlendOp.Lighter or BlendOp.DestinationOut
        or BlendOp.SourceAtop or BlendOp.DestinationOver or BlendOp.Xor or BlendOp.Clear
        || (Canvas2D.GpuBlendModes && (op == BlendOp.Screen || NeedsBackdrop(op)));

    /// <summary>[underhock] The modes whose result mixes both colours in a way no fixed blend function does: multiply, overlay,
    /// darken … luminosity. Each such draw is a batch of its own, over a fresh copy of the target.</summary>
    internal static bool NeedsBackdrop(BlendOp op) => op is >= BlendOp.Multiply and <= BlendOp.Luminosity and not BlendOp.Screen;

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private ref Inst Add(BlendOp op, Texture? tex, out int slot, bool mask = false, bool stops = false)
    {
        slot = -1;
        if (_n == _inst.Length)
            Array.Resize(ref _inst, _inst.Length * 2);
        var b = _batchCount > 0 ? _batches[_batchCount - 1] : null;
        if (b != null && b.Op == op && tex != null && !NeedsBackdrop(op))
        {
            for (int i = 0; i < b.SlotCount; i++)
            if (ReferenceEquals(b.Slots[i], tex))
            {
                slot = i;
                break;
            }
            if (slot < 0 && b.SlotCount < MaxSlots)
            {
                slot = b.SlotCount++;
                b.Slots[slot] = tex;
            }
            if (slot < 0)
                b = null;
        }
        if (b == null || b.Op != op || NeedsBackdrop(op))
        {
            if (_batchCount == _batches.Count)
                _batches.Add(new Batch());
            b = _batches[_batchCount++];
            b.Start = _n;
            b.Count = 0;
            b.Op = op;
            b.SlotCount = 0;
            b.UsesMask = false;
            b.UsesStops = false;
            Array.Clear(b.Slots);
            if (tex != null)
            {
                slot = 0;
                b.Slots[0] = tex;
                b.SlotCount = 1;
            }
        }
        b.Count++;
        if (mask)
            b.UsesMask = true;
        if (stops)
            b.UsesStops = true;
        ref var r = ref _inst[_n++];
        r = default;
        DrawsRecorded++;
        return ref r;
    }

    private static void SetMatrix(ref Inst r, in Affine m)
    {
        r.A = (float)m.A;
        r.B = (float)m.B;
        r.C = (float)m.C;
        r.D = (float)m.D;
        r.E = (float)m.E;
        r.F = (float)m.F;
    }

    private void SetClip(ref Inst r, int l, int t, int rr, int b)
    {
        r.K0 = Math.Max(0, l);
        r.K1 = Math.Max(0, t);
        r.K2 = Math.Min(_c.Width, rr);
        r.K3 = Math.Min(_c.Height, b);
    }

    /// <summary>A solid colour (premultiplied floats) over a local rect mapped by <paramref name="m"/>.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal void FillRect(in Affine m, double x0, double y0, double x1, double y1, float r, float g, float b, float a, BlendOp op, bool aa,
                           int cl, int ct, int cr, int cb)
    {
        ref var q = ref Add(op, null, out _);
        q.X0 = (float)x0;
        q.Y0 = (float)y0;
        q.X1 = (float)x1;
        q.Y1 = (float)y1;
        SetMatrix(ref q, m);
        q.Kind = KSolid;
        q.Flags = aa ? FAaRect : FNoAaRect;
        q.R = r * a;
        q.G = g * a;
        q.Bl = b * a;
        q.Al = a;
        SetClip(ref q, cl, ct, cr, cb);
        CpuValid = false;
    }

    /// <summary>An image (texels of <paramref name="tex"/>, a texture of <paramref name="tw"/>×<paramref name="th"/>): the local
    /// rect is the source rect in texels, <paramref name="m"/> maps texels to device pixels.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal void DrawImage(Texture tex, int tw, int th, in Affine m, double sx0, double sy0, double sx1, double sy1, int bx0, int by0, int bx1, int by1,
                            bool nearest, float alpha, BlendOp op, bool aa, int cl, int ct, int cr, int cb)
    {
        ref var q = ref Add(op, tex, out int slot);
        q.X0 = (float)sx0;
        q.Y0 = (float)sy0;
        q.X1 = (float)sx1;
        q.Y1 = (float)sy1;
        SetMatrix(ref q, m);
        q.Kind = nearest ? KImageNearest : KImage;
        q.Flags = aa ? FAaRect : FNoAaRect;
        q.P0 = 1f / tw;
        q.P1 = 1f / th;
        q.P2 = slot;
        q.Q0 = bx0;
        q.Q1 = by0;
        q.Q2 = bx1;
        q.Q3 = by1;
        q.R = q.G = q.Bl = q.Al = alpha;
        SetClip(ref q, cl, ct, cr, cb);
        CpuValid = false;
    }

    /// <summary>A gradient over a local rect (user space, <paramref name="m"/> = user → device).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal void FillGradient(in Affine m, double x0, double y0, double x1, double y1, CanvasGradient g, float alpha, BlendOp op, bool aa,
                               int cl, int ct, int cr, int cb, bool maskCoverage = false, int maskDx = 0, int maskDy = 0)
    {
        int row = AddStops(g, out int count, out bool opaque);
        if (row < 0)
        {
            Flush();
            row = AddStops(g, out count, out opaque);
        }
        ref var q = ref Add(op, null, out _, mask: maskCoverage, stops: true);
        q.X0 = (float)x0;
        q.Y0 = (float)y0;
        q.X1 = (float)x1;
        q.Y1 = (float)y1;
        SetMatrix(ref q, m);
        q.Kind = g.Kind switch
        {
            GradientKind.Linear => KLinear,
            GradientKind.Radial => KRadial,
            _ => KConic
        };
        int flags = (maskCoverage ? FMask : aa ? FAaRect : FNoAaRect) | (DitherGradients ? FDither : 0) | (opaque ? FOpaqueGrad : 0);
        q.Flags = flags;
        switch (g.Kind)
        {
            case GradientKind.Linear:
                q.P0 = (float)g.X0;
                q.P1 = (float)g.Y0;
                q.P2 = (float)g.X1;
                q.P3 = (float)g.Y1;
                break;
            case GradientKind.Radial:
                q.P0 = (float)g.X0;
                q.P1 = (float)g.Y0;
                q.P2 = (float)g.R0;
                q.Q0 = (float)g.X1;
                q.Q1 = (float)g.Y1;
                q.Q2 = (float)g.R1;
                break;
            default:
                q.P0 = (float)g.X0;
                q.P1 = (float)g.Y0;
                q.P2 = (float)g.Angle;
                break;
        }
        q.Al = alpha;
        q.S0 = row;
        q.S1 = count;
        if (maskCoverage)
        {
            q.S2 = maskDx;
            q.S3 = maskDy;
        }
        SetClip(ref q, cl, ct, cr, cb);
        CpuValid = false;
    }

    /// <summary>A solid colour through a coverage mask (A8, <paramref name="mw"/>×<paramref name="mh"/> at device
    /// (<paramref name="mx"/>, <paramref name="my"/>)) — filled / stroked paths and text. False: the mask does not fit the atlas.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal bool FillMask(ReadOnlySpan<byte> mask, int mx, int my, int mw, int mh, float r, float g, float b, float a, BlendOp op,
                           CanvasGradient? grad, in Affine userToDev, float gradAlpha, int cl, int ct, int cr, int cb)
    {
        if (!PlaceMask(mw, mh, out int ax, out int ay))
        {
            Flush();
            if (!PlaceMask(mw, mh, out ax, out ay))
                return false;
        }
        for (int y = 0; y < mh; y++)
            mask.Slice(y * mw, mw).CopyTo(_maskPx.AsSpan((ay + y) * _maskW + ax, mw));
        _maskUsedH = Math.Max(_maskUsedH, ay + mh);
        if (grad != null)
        {
            // the gradient's geometry is in user space: the quad is the user-space box of the mask rect, drawn through the CTM
            FillGradientMasked(userToDev, mx, my, mw, mh, grad, gradAlpha, op, cl, ct, cr, cb, ax - mx, ay - my);
            return true;
        }
        ref var q = ref Add(op, null, out _, mask: true);
        q.X0 = mx;
        q.Y0 = my;
        q.X1 = mx + mw;
        q.Y1 = my + mh;
        q.A = 1;
        q.D = 1;
        q.Kind = KSolid;
        q.Flags = FMask;
        q.R = r * a;
        q.G = g * a;
        q.Bl = b * a;
        q.Al = a;
        q.S2 = ax - mx;
        q.S3 = ay - my;
        SetClip(ref q, cl, ct, cr, cb);
        CpuValid = false;
        return true;
    }

    private void FillGradientMasked(in Affine userToDev, int mx, int my, int mw, int mh, CanvasGradient g, float alpha, BlendOp op,
                                    int cl, int ct, int cr, int cb, int dx, int dy)
    {
        // local space = user space: the device rect of the mask, mapped to user space, is drawn through userToDev. The quad's
        // device extent is the mask rect (padding / coverage come from the mask itself).
        var inv = userToDev.Invert();
        // bounding user-space rect of the device mask rect (an affine map: take the corners)
        Span<(double, double)> corners = stackalloc (double, double)[4];
        corners[0] = inv.Map(mx, my);
        corners[1] = inv.Map(mx + mw, my);
        corners[2] = inv.Map(mx, my + mh);
        corners[3] = inv.Map(mx + mw, my + mh);
        double ux0 = double.MaxValue, uy0 = double.MaxValue, ux1 = double.MinValue, uy1 = double.MinValue;
        foreach (var (x, y) in corners)
        {
            ux0 = Math.Min(ux0, x);
            uy0 = Math.Min(uy0, y);
            ux1 = Math.Max(ux1, x);
            uy1 = Math.Max(uy1, y);
        }
        FillGradient(userToDev, ux0, uy0, ux1, uy1, g, alpha, op, aa: false, Math.Max(cl, mx), Math.Max(ct, my), Math.Min(cr, mx + mw), Math.Min(cb, my + mh),
                     maskCoverage: true, maskDx: dx, maskDy: dy);
    }

    // ── gradient stops: one RGBA32F row per gradient (16 unpremultiplied colours, then 16 offsets as 4 texels) ──
    internal const int MaxStops = 16, StopsW = MaxStops + MaxStops / 4, StopsRows = 512;
    private float[] _stops = new float[StopsW * 4 * 64];
    private int _stopRows;
    private bool _stopsDirty;
    private Texture? _stopsTex;

    /// <summary>The gradient's stops as a row of the stops table (−1: the table is full); <paramref name="count"/> = stops.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private int AddStops(CanvasGradient g, out int count, out bool opaque)
    {
        count = Math.Min(g.Stops.Count, MaxStops);
        opaque = true;
        if (_stopRows >= StopsRows)
            return -1;
        int row = _stopRows++;
        _stopsDirty = true;
        int need = (row + 1) * StopsW * 4;
        if (_stops.Length < need)
            Array.Resize(ref _stops, Math.Max(need, _stops.Length * 2));
        int o = row * StopsW * 4;
        for (int i = 0; i < count; i++)
        {
            var (t, c) = g.Stops[i];
            float a = c.A8 / 255f;
            if (a < 1)
                opaque = false;
            _stops[o + i * 4] = c.R / 255f;
            _stops[o + i * 4 + 1] = c.G / 255f;
            _stops[o + i * 4 + 2] = c.B / 255f;
            _stops[o + i * 4 + 3] = a;
            _stops[o + MaxStops * 4 + i] = t;
        }
        return row;
    }

    // ── coverage masks: an A8 atlas filled per flush (shelf packing) ──
    // (at least the canvas: any coverage mask of a draw fits; 2048² for small canvases, to hold many masks between flushes)
    private int _maskW, _maskH;
    private byte[] _maskPx = Array.Empty<byte>();
    private int _maskShelfX, _maskShelfY, _maskShelfH, _maskUsedH;
    private Texture? _maskTex;

    private bool PlaceMask(int w, int h, out int x, out int y)
    {
        x = y = 0;
        if (_maskPx.Length == 0)
        {
            _maskW = Math.Max(2048, _c.Width);
            _maskH = Math.Max(2048, _c.Height);
            _maskPx = new byte[_maskW * _maskH];
        }
        if (w > _maskW || h > _maskH)
            return false;
        if (_maskShelfX + w > _maskW)
        {
            _maskShelfY += _maskShelfH;
            _maskShelfX = 0;
            _maskShelfH = 0;
        }
        if (_maskShelfY + h > _maskH)
            return false;
        x = _maskShelfX;
        y = _maskShelfY;
        _maskShelfX += w + 1;
        _maskShelfH = Math.Max(_maskShelfH, h + 1);
        return true;
    }

    // ── image sources: a texture per source, uploaded when the source changed ──
    private sealed class SrcTex
    {
        public Texture Tex = null!; public int Version = int.MinValue; public int W, H; public long Used; public int Consumer = -1;
    }
    private readonly Dictionary<object, SrcTex> _src = new(ReferenceEqualityComparer.Instance);
    private static readonly TextureOptions SrcOpts = new() { Srgb = false, Wrap = TextureWrap.Clamp, Smooth = true, Mipmaps = false, Anisotropy = 1 };
    private long _frame;

    /// <summary>The texture holding a source canvas's current pixels (uploaded / refreshed now; a texture that pending draws
    /// still sample is flushed first, so each draw sees the source as it was when it was drawn).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    internal Texture? SourceTexture(Canvas2D src, out int w, out int h)
    {
        w = src.Width;
        h = src.Height;
        if (w <= 0 || h <= 0)
            return null;
        // a source in GPU mode: its target (rendered up to now) — read its texture directly
        if (src._gpu is { Active: true } sg && !ReferenceEquals(sg, this) && sg.OnGlThread)
        {
            if (sg._n > 0)
                sg.Flush();
            if (!sg.GpuValid)
                sg.EnsureGpu();
            return sg._rt!.Texture;
        }
        int ver = src.ContentVersion;
        if (!_src.TryGetValue(src, out var e))
        {
            e = new SrcTex();
            e.Tex = Texture.Create("canvas2d:src", w, h, src.SurfacePxForUpload(), SrcOpts, register: false);
            e.Version = ver;
            e.W = w;
            e.H = h;
            e.Consumer = src.RegisterDirtyConsumer();
            src.TakeDirtyRows(e.Consumer);
            _src[src] = e;
            Uploads++;
        }
        else if (e.Version != ver || e.W != w || e.H != h)
        {
            if (Uses(e.Tex))
                Flush();
            var px = src.SurfacePxForUpload();
            var (top, bottom) = src.TakeDirtyRows(e.Consumer);
            if (e.W != w || e.H != h)
            {
                e.Tex.Upload(w, h, px, SrcOpts);
                e.W = w;
                e.H = h;
            }
            else if (bottom > top)
                e.Tex.UpdateFrom(0, top, w, bottom - top, px, w, regenerateMipmaps: false);
            e.Version = ver;
            Uploads++;
        }
        e.Used = _frame;
        return e.Tex;
    }

    /// <summary>The cached texture of an immutable source at <paramref name="version"/>, or null.</summary>
    internal Texture? CachedTexture(object key, int version)
    {
        if (!_src.TryGetValue(key, out var e) || e.Version != version)
            return null;
        e.Used = _frame;
        return e.Tex;
    }

    /// <summary>A texture for premultiplied RGBA pixels (an image source) — uploaded when the version changes (−1: every use).</summary>
    internal Texture? PixelsTexture(object key, byte[] premul, int w, int h, int version)
    {
        if (w <= 0 || h <= 0)
            return null;
        if (!_src.TryGetValue(key, out var e))
        {
            e = new SrcTex { Tex = Texture.Create("canvas2d:img", w, h, premul, SrcOpts, register: false), Version = version, W = w, H = h };
            _src[key] = e;
            Uploads++;
        }
        else if (e.Version != version || version < 0 || e.W != w || e.H != h)
        {
            if (Uses(e.Tex))
                Flush();
            e.Tex.Upload(w, h, premul, SrcOpts);
            e.W = w;
            e.H = h;
            e.Version = version;
            Uploads++;
        }
        e.Used = _frame;
        return e.Tex;
    }

    private bool Uses(Texture t)
    {
        for (int i = 0; i < _batchCount; i++)
        {
            var b = _batches[i];
            for (int s = 0; s < b.SlotCount; s++)
            if (ReferenceEquals(b.Slots[s], t))
                return true;
        }
        return false;
    }

    // ══════════════════════════════════════════════════════════════════════════════════════════════════════════════
    //  Rendering
    // ══════════════════════════════════════════════════════════════════════════════════════════════════════════════

    private static GpuCanvasShader? _shader;
    private static Texture? _dummy;
    private static uint _vao, _vbo;
    private static int _vboCapacity;
    private static bool _glReady;

    /// <summary>Render the recorded draws into the target, in order.</summary>
    internal unsafe void Flush()
    {
        if (_n == 0)
        {
            _batchCount = 0;
            return;
        }
        if (!OnGlThread)
            return;
        if (!GpuValid)
            EnsureGpu();
        var gl = Gfx.Ctx;
        EnsureGl(gl);
        var saved = PassState.Save(gl);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _rt!.Fbo);
        gl.Viewport(0, 0, (uint)_rt.Width, (uint)_rt.Height);
        saved.DisableForPasses(gl);
        bool srgb = gl.IsEnabled(EnableCap.FramebufferSrgb);
        if (srgb)
            gl.Disable(EnableCap.FramebufferSrgb);
        gl.Enable(EnableCap.Blend);
        // instances
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        if (_n > _vboCapacity)
        {
            _vboCapacity = Math.Max(_n, _vboCapacity * 2);
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_vboCapacity * InstSize), null, BufferUsageARB.DynamicDraw);
        }
        fixed (Inst* p = _inst)
            gl.BufferSubData(BufferTargetARB.ArrayBuffer, 0, (nuint)(_n * InstSize), p);
        // tables
        // every sampler unit the program declares gets a texture of ours (a unit left holding this very target — the DOM samples
        // it — would read the texture being drawn into)
        UploadStops(gl);
        if (_maskUsedH > 0)
            UploadMask(gl);   // (the A8 atlas texture exists only once a coverage mask was drawn)
        _dummy ??= Texture.Create("canvas2d:none", 1, 1, new byte[4], SrcOpts, register: false);
        var sh = _shader!;
        sh.Use();
        sh.SetUniform(sh.Size, new System.Numerics.Vector2(_rt.Width, _rt.Height));
        _stopsTex!.Activate(6);
        (_maskTex ?? _dummy).Activate(7);
        for (int i = 0; i < _batchCount; i++)
        {
            var b = _batches[i];
            if (b.Count == 0)
                continue;
            bool blendInShader = NeedsBackdrop(b.Op);
            if (blendInShader)
                CopyBackdrop(gl);
            SetBlend(gl, b.Op);
            sh.SetUniform("u_blend", blendInShader ? (int)b.Op : 0);
            for (int s = 0; s < MaxSlots; s++)
                (s < b.SlotCount ? b.Slots[s]! : _dummy).Activate(s);
            (blendInShader ? _backdrop!.Texture : _dummy).Activate(8);
            if (gl.SupportsBaseInstance)
                gl.DrawArraysInstancedBaseInstance(PrimitiveType.TriangleStrip, 0, 4, (uint)b.Count, (uint)b.Start);
            else
            {
                PointAttributes(gl, b.Start);
                gl.DrawArraysInstanced(PrimitiveType.TriangleStrip, 0, 4, (uint)b.Count);
            }
        }
        if (!gl.SupportsBaseInstance)
            PointAttributes(gl, 0);
        gl.BindVertexArray(0);
        gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
        if (srgb)
            gl.Enable(EnableCap.FramebufferSrgb);
        saved.Restore(gl);
        FullscreenPass.ForgetBindings();
        _rt.MarkChanged();
        LastFlushDraws += _n;
        _n = 0;
        _batchCount = 0;
        _stopRows = 0;
        _maskShelfX = _maskShelfY = _maskShelfH = 0;
        Flushes++;
    }

    // what is painted so far, where the shader can read it (a draw cannot sample the texture it writes)
    private void CopyBackdrop(GfxContext gl)
    {
        _backdrop ??= new RenderTexture("canvas2d:backdrop", _rt!.Width, _rt.Height, RenderTextureFormat.Rgba8, smooth: false);
        int w = _rt!.Width;
        int h = _rt.Height;
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _rt.Fbo);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, _backdrop.Fbo);
        gl.BlitFramebuffer(0, 0, w, h, 0, 0, w, h, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _rt.Fbo);
    }

    private static void SetBlend(GfxContext gl, BlendOp op)
    {
        if (NeedsBackdrop(op))
        {
            // the shader wrote the finished colour
            gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.Zero, BlendingFactor.One, BlendingFactor.Zero);
            return;
        }
        switch (op)
        {
            case BlendOp.Screen:
                gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcColor, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                break;
            case BlendOp.Lighter:
                gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.One, BlendingFactor.One, BlendingFactor.One);
                break;
            case BlendOp.DestinationOut:
            case BlendOp.Clear:
                gl.BlendFuncSeparate(BlendingFactor.Zero, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.Zero, BlendingFactor.OneMinusSrcAlpha);
                break;
            case BlendOp.SourceAtop:
                gl.BlendFuncSeparate(BlendingFactor.DstAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.Zero, BlendingFactor.One);
                break;
            case BlendOp.DestinationOver:
                gl.BlendFuncSeparate(BlendingFactor.OneMinusDstAlpha, BlendingFactor.One, BlendingFactor.OneMinusDstAlpha, BlendingFactor.One);
                break;
            case BlendOp.Xor:
                gl.BlendFuncSeparate(BlendingFactor.OneMinusDstAlpha, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.OneMinusDstAlpha, BlendingFactor.OneMinusSrcAlpha);
                break;
            default:
                gl.BlendFuncSeparate(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha, BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha);
                break;
        }
    }

    private unsafe void UploadStops(GfxContext gl)
    {
        if (_stopsTex == null)
        {
            _stopsTex = Texture.CreateBlank("canvas2d:stops", StopsW, StopsRows);
            _stopsTex.Bind();
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba32f, StopsW, StopsRows, 0, PixelFormat.Rgba, PixelType.Float, (void*)0);
            _stopsTex.SetStorage(StopsW, StopsRows, TexelType.Float);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        }
        if (_stopRows > 0 && _stopsDirty)
            _stopsTex.Update(0, 0, StopsW, _stopRows, _stops.AsSpan(0, _stopRows * StopsW * 4), regenerateMipmaps: false);
        _stopsDirty = false;
    }

    private unsafe void UploadMask(GfxContext gl)
    {
        if (_maskTex == null)
        {
            if (_maskW == 0)
            {
                _maskW = Math.Max(2048, _c.Width);
                _maskH = Math.Max(2048, _c.Height);
            }
            _maskTex = Texture.CreateBlank("canvas2d:mask", _maskW, _maskH);
            _maskTex.Bind();
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.R8, (uint)_maskW, (uint)_maskH, 0, PixelFormat.Red, PixelType.UnsignedByte, (void*)0);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
        }
        int rows = Math.Min(_maskH, _maskShelfY + _maskShelfH);
        if (rows <= 0 || _maskUsedH == 0)
            return;
        _maskTex.Bind();
        gl.PixelStore(PixelStoreParameter.UnpackAlignment, 1);
        fixed (byte* p = _maskPx)
            gl.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, (uint)_maskW, (uint)rows, PixelFormat.Red, PixelType.UnsignedByte, p);
        // the atlas is reused from the top at the next flush: clear what was written
        Array.Clear(_maskPx, 0, rows * _maskW);
        _maskUsedH = 0;
    }

    /// <summary>Called once per DOM frame: textures of sources not drawn for a while are released.</summary>
    internal void EndFrame()
    {
        CollectGarbage();
        _frame++;
        FrameReadbacks = 0;
        FrameFallbacks = 0;
        LastFlushDraws = 0;
        if ((_frame & 63) != 0 || _src.Count == 0)
            return;
        List<object>? dead = null;
        foreach (var (k, e) in _src)
        if (_frame - e.Used > 240)
            (dead ??= new()).Add(k);
        if (dead != null)
        foreach (var k in dead)
        {
            _src[k].Tex.Dispose();
            _src.Remove(k);
        }
    }

    private static unsafe void EnsureGl(GfxContext gl)
    {
        if (_glReady)
            return;
        _glReady = true;
        _shader = new GpuCanvasShader();
        _vao = gl.GenVertexArray();
        _vbo = gl.GenBuffer();
        gl.BindVertexArray(_vao);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _vbo);
        _vboCapacity = 256;
        gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_vboCapacity * InstSize), null, BufferUsageARB.DynamicDraw);
        for (uint loc = 0; loc < InstFloats / 4; loc++)
        {
            gl.EnableVertexAttribArray(loc);
            gl.VertexAttribDivisor(loc, 1);
        }
        PointAttributes(gl, 0);
        gl.BindVertexArray(0);
    }

    private static unsafe void PointAttributes(GfxContext gl, int first)
    {
        int off = first * InstSize;
        for (uint loc = 0; loc < InstFloats / 4; loc++)
        {
            gl.VertexAttribPointer(loc, 4, VertexAttribPointerType.Float, false, InstSize, (void*)off);
            off += 16;
        }
    }

    private sealed class GpuCanvasShader : Shader
    {
        public readonly Location Size;
        public GpuCanvasShader() : base("canvas2d-gpu")
        {
            LenientUniforms = true;
            Load(Vert, Frag);
            Use();
            for (int s = 0; s < MaxSlots; s++)
                SetUniform("u_t" + s, s);
            SetUniform("u_stops", 6);
            SetUniform("u_mask", 7);
            SetUniform("u_backdrop", 8);
            Size = Uniform("u_size");
        }

        // device y grows downwards and lands on texture row y (row 0 = the top of the picture: TopDown)
        private const string Vert = @"#version 410 core
layout(location=0) in vec4 a_rect;
layout(location=1) in vec4 a_m0;
layout(location=2) in vec4 a_m1;
layout(location=3) in vec4 a_p;
layout(location=4) in vec4 a_q;
layout(location=5) in vec4 a_col;
layout(location=6) in vec4 a_clip;
layout(location=7) in vec4 a_g;
uniform vec2 u_size;
out vec2 v_dev;
flat out vec4 v_rect; flat out vec4 v_inv; flat out vec2 v_t; flat out vec2 v_kf;
flat out vec4 v_p; flat out vec4 v_q; flat out vec4 v_col; flat out vec4 v_clip; flat out vec4 v_g; flat out vec4 v_drect;
void main() {
    vec2 corner = vec2(float(gl_VertexID & 1), float((gl_VertexID >> 1) & 1));
    float A = a_m0.x, B = a_m0.y, C = a_m0.z, D = a_m0.w, E = a_m1.x, F = a_m1.y;
    int flags = int(a_m1.w);
    // one device pixel of padding around the rect (coverage is computed per fragment)
    float sx = length(vec2(A, B)), sy = length(vec2(C, D));
    vec2 pad = (flags & 4) != 0 ? vec2(0.0) : vec2(1.0 / max(sx, 1e-6), 1.0 / max(sy, 1e-6));
    vec2 local = mix(a_rect.xy - pad, a_rect.zw + pad, corner);
    vec2 dev = vec2(A * local.x + C * local.y + E, B * local.x + D * local.y + F);
    // the clip rect bounds the quad (fragments outside it are discarded anyway)
    if (B == 0.0 && C == 0.0) dev = clamp(dev, a_clip.xy, a_clip.zw);
    gl_Position = vec4(dev.x / u_size.x * 2.0 - 1.0, dev.y / u_size.y * 2.0 - 1.0, 0.0, 1.0);
    v_dev = dev;
    float det = A * D - B * C;
    float id = det != 0.0 ? 1.0 / det : 0.0;
    v_inv = vec4(D * id, -C * id, -B * id, A * id);   // local.x = inv.x·dx + inv.y·dy, local.y = inv.z·dx + inv.w·dy
    v_t = vec2(E, F);
    v_rect = a_rect; v_kf = vec2(a_m1.z, a_m1.w);
    v_p = a_p; v_q = a_q; v_col = a_col; v_clip = a_clip; v_g = a_g;
    // the rect's device bounds (non-AA rects: pixel centres inside [l, r) x [t, b))
    vec2 d0 = vec2(A * a_rect.x + C * a_rect.y + E, B * a_rect.x + D * a_rect.y + F);
    vec2 d1 = vec2(A * a_rect.z + C * a_rect.w + E, B * a_rect.z + D * a_rect.w + F);
    v_drect = vec4(min(d0, d1), max(d0, d1));
}";

        private const string Frag = @"#version 410 core
in vec2 v_dev;
flat in vec4 v_rect; flat in vec4 v_inv; flat in vec2 v_t; flat in vec2 v_kf;
flat in vec4 v_p; flat in vec4 v_q; flat in vec4 v_col; flat in vec4 v_clip; flat in vec4 v_g; flat in vec4 v_drect;
uniform sampler2D u_t0; uniform sampler2D u_t1; uniform sampler2D u_t2; uniform sampler2D u_t3; uniform sampler2D u_t4; uniform sampler2D u_t5;
uniform sampler2D u_stops; uniform sampler2D u_mask; uniform sampler2D u_backdrop;
uniform int u_blend;   // a BlendOp blended here over u_backdrop, 0 = left to the blender
out vec4 fragColor;

vec4 samp(int s, vec2 uv) {
    if (s == 0) return texture(u_t0, uv); if (s == 1) return texture(u_t1, uv); if (s == 2) return texture(u_t2, uv);
    if (s == 3) return texture(u_t3, uv); if (s == 4) return texture(u_t4, uv); return texture(u_t5, uv);
}
vec4 fetch(int s, ivec2 p) {
    if (s == 0) return texelFetch(u_t0, p, 0); if (s == 1) return texelFetch(u_t1, p, 0); if (s == 2) return texelFetch(u_t2, p, 0);
    if (s == 3) return texelFetch(u_t3, p, 0); if (s == 4) return texelFetch(u_t4, p, 0); return texelFetch(u_t5, p, 0);
}

// two-point conical gradient t (the CPU shader's RadialT): NaN-free, -1 = nothing drawn
float radialT(vec2 p, vec2 c0, float r0, vec2 c1, float r1, out bool ok) {
    ok = true;
    vec2 cd = c1 - c0; float dr = r1 - r0; vec2 pd = p - c0;
    if (cd.x == 0.0 && cd.y == 0.0) {
        if (dr == 0.0) { ok = false; return 0.0; }
        float w0 = (length(pd) - r0) / dr;
        ok = r0 + w0 * dr >= 0.0; return w0;
    }
    float a = dot(cd, cd) - dr * dr;
    float b = dot(pd, cd) + r0 * dr;
    float c = dot(pd, pd) - r0 * r0;
    if (abs(a) < 1e-9) {
        if (b == 0.0) { ok = false; return 0.0; }
        float w = c / (2.0 * b);
        ok = r0 + w * dr >= 0.0; return w;
    }
    float disc = b * b - a * c;
    if (disc < 0.0) { ok = false; return 0.0; }
    float sq = sqrt(disc);
    float w1 = (b + sq) / a, w2 = (b - sq) / a;
    float hi = max(w1, w2), lo = min(w1, w2);
    if (r0 + hi * dr >= 0.0) return hi;
    if (r0 + lo * dr >= 0.0) return lo;
    ok = false; return 0.0;
}

vec4 gradient(int kind, vec2 p, ivec2 dpx) {
    bool ok = true; float t;
    if (kind == 3) { vec2 d = v_p.zw - v_p.xy; float l2 = dot(d, d); if (l2 == 0.0) return vec4(0.0); t = dot(p - v_p.xy, d) / l2; }
    else if (kind == 4) t = radialT(p, v_p.xy, v_p.z, v_q.xy, v_q.z, ok);
    else { float a = atan(p.y - v_p.y, p.x - v_p.x) - v_p.z; t = a / 6.283185307179586; t -= floor(t); }
    if (!ok) return vec4(0.0);
    t = clamp(t, 0.0, 1.0);
    int row = int(v_g.x), n = int(v_g.y);
    float t0 = texelFetch(u_stops, ivec2(16, row), 0).x;
    vec4 c;
    if (t < t0) c = texelFetch(u_stops, ivec2(0, row), 0);
    else {
        c = texelFetch(u_stops, ivec2(n - 1, row), 0);
        float tl = t0;
        for (int k = 0; k + 1 < n; k++) {
            float tr = texelFetch(u_stops, ivec2(16 + ((k + 1) >> 2), row), 0)[(k + 1) & 3];
            if (tl < tr && t >= tl && t < tr) {
                vec4 cl = texelFetch(u_stops, ivec2(k, row), 0), cr = texelFetch(u_stops, ivec2(k + 1, row), 0);
                vec4 f = (cr - cl) / (tr - tl);
                c = t * f + (cl - f * tl);
                break;
            }
            tl = tr;
        }
    }
    int flags = int(v_kf.y);
    if ((flags & 16) == 0) c.rgb *= c.a;
    c *= v_col.a;
    if ((flags & 8) != 0) {
        // Skia's 8x8 ordered dither, 1/255 range, clamped to [0, a]
        uint X = uint(dpx.x), Y = uint(dpx.y) ^ X;
        uint M = (Y & 1u) << 5 | (X & 1u) << 4 | (Y & 2u) << 2 | (X & 2u) << 1 | (Y & 4u) >> 1 | (X & 4u) >> 2;
        float d = (float(M) * (2.0 / 128.0) - 63.0 / 128.0) * (1.0 / 255.0);
        c.rgb = clamp(c.rgb + d, vec3(0.0), vec3(c.a));
    }
    return c;
}

// one channel of a separable mode, premultiplied (Blend.Sep): s over d
float blendChannel(float s, float sa, float d, float da) {
    float rest = s * (1.0 - da) + d * (1.0 - sa);
    if (u_blend == 11) return rest + s * d;                                          // multiply
    if (u_blend == 14) return s + d - max(s * da, d * sa);                           // darken
    if (u_blend == 15) return s + d - min(s * da, d * sa);                           // lighten
    if (u_blend == 20) return s + d - 2.0 * min(s * da, d * sa);                     // difference
    if (u_blend == 21) return s + d - 2.0 * s * d;                                   // exclusion
    float hard = sa * da - 2.0 * (da - d) * (sa - s);
    if (u_blend == 13) return rest + (2.0 * d <= da ? 2.0 * s * d : hard);           // overlay
    if (u_blend == 18) return rest + (2.0 * s <= sa ? 2.0 * s * d : hard);           // hard-light
    if (u_blend == 16) {                                                             // color-dodge
        if (d == 0.0) return s * (1.0 - da);
        if (s == sa) return s + d * (1.0 - sa);
        return rest + sa * min(da, (d * sa) / (sa - s));
    }
    if (u_blend == 17) {                                                             // color-burn
        if (d == da) return d + s * (1.0 - da);
        if (s == 0.0) return d * (1.0 - sa);
        return rest + sa * (da - min(da, (da - d) * sa / s));
    }
    float m = da > 0.0 ? d / da : 0.0, s2 = 2.0 * s, m4 = 4.0 * m;                   // soft-light
    if (s2 <= sa) return rest + d * (sa + (s2 - sa) * (1.0 - m));
    float lift = 4.0 * d <= da ? (m4 * m4 + m4) * (m - 1.0) + 7.0 * m : sqrt(m) - m;
    return rest + d * sa + da * (s2 - sa) * lift;
}

float lum(vec3 c) { return dot(c, vec3(0.30, 0.59, 0.11)); }
float sat(vec3 c) { return max(c.r, max(c.g, c.b)) - min(c.r, min(c.g, c.b)); }
vec3 withSat(vec3 c, float s) {
    float range = sat(c);
    return range == 0.0 ? vec3(0.0) : (c - min(c.r, min(c.g, c.b))) * s / range;
}
vec3 clipColor(vec3 c, float a) {
    float lo = min(c.r, min(c.g, c.b)), hi = max(c.r, max(c.g, c.b)), l = lum(c);
    if (lo < 0.0 && l != lo) c = l + (c - l) * (l / (l - lo));
    if (hi > a && l != hi) c = l + (c - l) * ((a - l) / (hi - l));
    return max(c, vec3(0.0));
}

// the drawn colour over what is painted, both premultiplied (Blend.Apply)
vec4 blendOver(vec4 s, vec4 d) {
    float a = s.a + d.a - s.a * d.a;
    if (u_blend < 22)
        return vec4(blendChannel(s.r, s.a, d.r, d.a), blendChannel(s.g, s.a, d.g, d.a), blendChannel(s.b, s.a, d.b, d.a), a);
    vec3 c;
    float l = lum(d.rgb) * s.a;
    if (u_blend == 22) c = withSat(s.rgb * s.a, sat(d.rgb) * s.a);                   // hue
    else if (u_blend == 23) c = withSat(d.rgb * s.a, sat(s.rgb) * d.a);              // saturation
    else if (u_blend == 24) c = s.rgb * d.a;                                         // color
    else { c = d.rgb * s.a; l = lum(s.rgb) * d.a; }                                  // luminosity
    c = clipColor(c + (l - lum(c)), s.a * d.a);
    return vec4(s.rgb * (1.0 - d.a) + d.rgb * (1.0 - s.a) + c, a);
}

void main() {
    vec2 dev = v_dev;
    // a pixel this draw leaves alone is discarded, or, where the blend happens here, written back as it was
    bool clipped = dev.x < v_clip.x || dev.y < v_clip.y || dev.x >= v_clip.z || dev.y >= v_clip.w;
    if (clipped && u_blend == 0) discard;
    int kind = int(v_kf.x), flags = int(v_kf.y);
    vec2 rel = dev - v_t;
    vec2 local = vec2(v_inv.x * rel.x + v_inv.y * rel.y, v_inv.z * rel.x + v_inv.w * rel.y);
    float cov = 1.0;
    if ((flags & 1) != 0) {
        // analytic box coverage of the rect: distances to its edges in device pixels
        float gx = length(v_inv.xy), gy = length(v_inv.zw);
        float dl = (local.x - v_rect.x) / gx, dr = (v_rect.z - local.x) / gx;
        float dt = (local.y - v_rect.y) / gy, db = (v_rect.w - local.y) / gy;
        float cx = clamp(min(dl, 0.5) + min(dr, 0.5), 0.0, 1.0), cy = clamp(min(dt, 0.5) + min(db, 0.5), 0.0, 1.0);
        cov = cx * cy;
        if (cov <= 0.0 && u_blend == 0) discard;
    } else if ((flags & 2) != 0) {
        if (dev.x < v_drect.x || dev.x >= v_drect.z || dev.y < v_drect.y || dev.y >= v_drect.w) cov = 0.0;
        if (cov <= 0.0 && u_blend == 0) discard;
    } else if ((flags & 4) != 0) {
        cov = texelFetch(u_mask, ivec2(floor(dev) + v_g.zw), 0).r;
        if (cov <= 0.0 && u_blend == 0) discard;
    }
    vec4 c;
    if (kind == 0) c = v_col;
    else if (kind == 1) {
        vec2 p = clamp(local, v_q.xy + 0.5, v_q.zw - 0.5);
        c = samp(int(v_p.z), p * v_p.xy) * v_col.a;
    } else if (kind == 2) {
        ivec2 p = ivec2(floor(clamp(local, v_q.xy, v_q.zw - 0.001)));
        c = fetch(int(v_p.z), p) * v_col.a;
    } else c = gradient(kind, local, ivec2(floor(dev)));
    if (u_blend != 0) {
        vec4 painted = texelFetch(u_backdrop, ivec2(floor(dev)), 0);
        fragColor = clipped || cov <= 0.0 ? painted : mix(painted, blendOver(c, painted), cov);
        return;
    }
    fragColor = c * cov;
}";
    }
}

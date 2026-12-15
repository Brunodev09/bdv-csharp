using Silk.NET.OpenGL;
using BdvEngine.Dom.Paint;

namespace BdvEngine.Dom;

// [dom-gpu] The GPU canvas: a DOM <canvas> whose drawing buffer is an engine GPU texture — what a WebGL canvas is in the
// browser. Render into it with the engine (FullscreenPass, RenderTexture chains, Gfx.Ctx draws); the DOM's GPU painter
// samples the texture itself in paint order — CSS size, object-fit, border-radius, opacity, transforms, filters, blend
// modes, z-order like any canvas — with no CPU copy and no upload.
//
//   var el = (HTMLCanvasElement)document.createElement("canvas");
//   el.width = 960; el.height = 540;                    // the drawing buffer (CSS sizes the element, like any canvas)
//   var gpu = el.getGpuContext();                       // ≈ getContext('webgl', { alpha: true, premultipliedAlpha: true })
//   fx.SetTexture("tSrc", noise).Draw(gpu.target);      // render: the DOM shows it this frame (no present call needed)
//
// Docs: AGENTS.md "HTML DOM" → "GPU canvas"; gate: tools/check_dom_gpu_canvas.cs.

/// <summary>[dom-gpu] Which row of a texture holds the top of the picture.</summary>
public enum TextureRows
{
    /// <summary>Row 0 is the bottom (render textures, WebGL drawing buffers: <c>gl_FragCoord.y</c> grows upwards).</summary>
    BottomUp,
    /// <summary>Row 0 is the top (textures made from images and canvases).</summary>
    TopDown,
}

/// <summary>[dom-gpu] Options of <see cref="HTMLCanvasElement.getGpuContext"/> (WebGL's context attributes).</summary>
public sealed class GpuCanvasOptions
{
    /// <summary>Storage of the drawing buffer <see cref="GpuCanvasContext.target"/>: <c>Rgba8</c> (WebGL's default drawing
    /// buffer), <c>Rgba16f</c> / <c>Rgba32f</c> (WebGL2 <c>drawingBufferStorage(RGBA16F)</c>: values above 1 kept in the
    /// buffer; the window shows them clamped). A float texture shown through an <c>Rgba8</c> canvas
    /// (<see cref="GpuCanvasContext.setTexture(Texture?, TextureRows)"/>) is converted to 8 bits on the GPU, clamped and
    /// rounded, exactly as an RGBA8 drawing buffer would hold it.</summary>
    public RenderTextureFormat format { get; init; } = RenderTextureFormat.Rgba8;
    /// <summary>WebGL <c>alpha</c>: false = an opaque canvas (its alpha channel is ignored: what is under it never shows).</summary>
    public bool alpha { get; init; } = true;
    /// <summary>WebGL <c>premultipliedAlpha</c>: the texels' colour is premultiplied by alpha (true, the default) or straight
    /// (false: premultiplied on the GPU when the content changes, as the compositor does).</summary>
    public bool premultipliedAlpha { get; init; } = true;
}

/// <summary>[dom-gpu] A <c>&lt;canvas&gt;</c>'s GPU drawing buffer (<see cref="HTMLCanvasElement.getGpuContext"/>): the DOM paints
/// <see cref="target"/> (or a texture given to <see cref="setTexture(Texture?, TextureRows)"/>) itself, in paint order, with
/// no readback and no upload.</summary>
public sealed class GpuCanvasContext : ICanvasSurface, IDisposable
{
    private readonly HTMLCanvasElement _el;
    private RenderTexture? _target;
    private Texture? _ext;                 // setTexture: shown instead of _target
    private RenderTexture? _extRt;         // (its render texture, when it is one: change tracking)
    private TextureRows _extRows;
    private RenderTexture? _shown;         // 8-bit / premultiplied copy when the content needs a conversion
    private FullscreenPass? _convert;
    private long _shownVersion = long.MinValue;
    private Texture? _stamped; private long _stampedVersion = long.MinValue;
    private bool _disposed;

    internal GpuCanvasContext(HTMLCanvasElement canvas, GpuCanvasOptions options)
    {
        _el = canvas;
        this.options = options;
    }

    /// <summary>The element.</summary>
    public HTMLCanvasElement canvas => _el;
    /// <summary>The options it was created with.</summary>
    public GpuCanvasOptions options
    {
        get;
    }
    /// <summary>The drawing buffer's size: the canvas' <c>width</c> / <c>height</c> (at least 1).</summary>
    public int drawingBufferWidth => Math.Max(1, _el.width);
    public int drawingBufferHeight => Math.Max(1, _el.height);

    /// <summary>The drawing buffer: a <see cref="RenderTexture"/> of <c>canvas.width × canvas.height</c> in
    /// <see cref="GpuCanvasOptions.format"/>, row 0 = the bottom (<c>gl_FragCoord</c>, like a WebGL canvas), premultiplied
    /// alpha unless the options say otherwise. Created on first use (it needs the GPU context); the same object for the
    /// context's life — setting <c>canvas.width</c> / <c>height</c> reallocates it (cleared, like WebGL). Draws through
    /// <see cref="FullscreenPass.Draw(RenderTexture)"/> / <see cref="RenderTexture.Clear"/> show on the next DOM paint by
    /// themselves; after other draws into its <see cref="RenderTexture.Fbo"/> call <see cref="present"/>.</summary>
    public RenderTexture target
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_target == null)
            {
                _target = new RenderTexture("gpucanvas", drawingBufferWidth, drawingBufferHeight, options.format);
                if (_ext == null)
                    _el.SurfaceChanged();
            }
            return _target;
        }
    }

    /// <summary>Show <paramref name="texture"/> instead of <see cref="target"/>: no copy, sampled where the canvas paints (null =
    /// back to <see cref="target"/>). The canvas' <c>width</c> / <c>height</c> become the texture's size (its intrinsic size:
    /// CSS scales it like any canvas). A plain texture may change at any time: it is drawn live and never kept in a cached
    /// layer; a render texture's (<see cref="setTexture(RenderTexture?)"/>) changes are tracked.</summary>
    public void setTexture(Texture? texture, TextureRows rows = TextureRows.BottomUp) => SetShown(texture, null, rows);

    /// <summary>Show a render texture (row 0 = bottom) instead of <see cref="target"/>: no copy; layers holding the canvas are
    /// redrawn only when its <see cref="RenderTexture.ContentVersion"/> changes.</summary>
    public void setTexture(RenderTexture? texture) => SetShown(texture?.Texture, texture, TextureRows.BottomUp);

    private void SetShown(Texture? tex, RenderTexture? rt, TextureRows rows)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (ReferenceEquals(tex, _ext) && rows == _extRows)
            return;
        Unstamp();
        _ext = tex;
        _extRt = rt;
        _extRows = rows;
        _shownVersion = long.MinValue;
        if (tex != null && (tex.Width != _el.width || tex.Height != _el.height))
        {
            _el.width = tex.Width;
            _el.height = tex.Height;
        }
        _el.SurfaceChanged();
    }

    /// <summary>The texture shown now: <see cref="target"/>'s or the one given to <see cref="setTexture(Texture?, TextureRows)"/>.</summary>
    public Texture? texture => _ext ?? _target?.Texture;

    /// <summary>The drawing buffer changed by means the engine does not track (draws into <see cref="RenderTexture.Fbo"/>
    /// through <c>Gfx.Ctx</c>, a mesh renderer, a compute pass): layers that hold the canvas are redrawn.</summary>
    public void present()
    {
        if (_ext == null)
            _target?.MarkChanged();
        else
            _extRt?.MarkChanged();
    }

    /// <summary>The pixels shown now, read back from the GPU (blocking): a premultiplied <see cref="Canvas2D"/> of
    /// <c>canvas.width × canvas.height</c>, row 0 = the top — what <c>toDataURL</c> and <c>drawImage(canvas)</c> use. For
    /// screenshots and thumbnails, not per frame.</summary>
    public Canvas2D snapshot()
    {
        int w = Math.Max(0, _el.width), h = Math.Max(0, _el.height);
        var src = Source(out var rows, out _);
        if (_disposed || src == null || w == 0 || h == 0 || !Gfx.HasGpu)
            return new Canvas2D(w, h);
        bool converts = NeedsConversion(src);
        if (converts)
        {
            Sync(force: true);
            src = _shown!.Texture;
        }
        var f = ReadTexels(src);
        int tw = src.Width, th = src.Height;
        var c = new Canvas2D(tw, th);
        var dst = c.PremultipliedPixels;
        bool opaque = !options.alpha;
        for (int y = 0; y < th; y++)
        {
            int sy = rows == TextureRows.BottomUp ? th - 1 - y : y;
            int si = sy * tw * 4, di = y * tw * 4;
            for (int x = 0; x < tw; x++, si += 4, di += 4)
            {
                // the GPU's float → unorm conversion: clamp, round to nearest
                for (int k = 0; k < 4; k++)
                {
                    float v = f[si + k];
                    dst[di + k] = v <= 0 ? (byte)0 : v >= 1 ? (byte)255 : (byte)(v * 255f + 0.5f);
                }
                if (opaque)
                    dst[di + 3] = 255;   // alpha: false — the colour over black, alpha 1
            }
        }
        c.Invalidate();
        if (tw == w && th == h)
            return c;
        var scaled = new Canvas2D(w, h);   // a texture of another size, stretched over the canvas like the DOM shows it
        scaled.drawImage(c, 0, 0, w, h);
        return scaled;
    }

    /// <summary>Release the drawing buffer (and its conversion copy). The canvas shows nothing afterwards. A context that is
    /// never disposed releases them once the canvas is garbage (like a WebGL context in the browser).</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        GC.SuppressFinalize(this);
        Unstamp();
        _target?.Dispose();
        _target = null;
        _shown?.Dispose();
        _shown = null;
        _convert?.Dispose();
        _convert = null;
        _ext = null;
        _extRt = null;
        _el.SurfaceChanged();
    }

    // a context dropped without Dispose: its GPU objects are released on the render thread (Painter.Render → Collect)
    private static readonly System.Collections.Concurrent.ConcurrentQueue<IDisposable> _garbage = new();
    ~GpuCanvasContext()
    {
        if (_disposed)
            return;
        if (_target != null)
            _garbage.Enqueue(_target);
        if (_shown != null)
            _garbage.Enqueue(_shown);
        if (_convert != null)
            _garbage.Enqueue(_convert);
    }
    /// <summary>Release the GPU objects of collected contexts (render thread, every DOM frame).</summary>
    internal static void Collect()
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

    // ── what the DOM painter sees (ICanvasSurface) ───────────────────────────────────────────────────────────────────

    Texture? ICanvasSurface.SurfaceTexture(int canvasWidth, int canvasHeight, out float u1, out float v1)
    {
        u1 = v1 = 1;
        if (_disposed)
            return null;
        var src = Source(out _, out _);
        if (src == null)
            return null;
        return NeedsConversion(src) ? _shown?.Texture : src;
    }

    Canvas2D? ICanvasSurface.Snapshot(int canvasWidth, int canvasHeight) => snapshot();

    bool ICanvasSurface.TopDown => _ext != null && _extRows == TextureRows.TopDown;

    bool ICanvasSurface.Opaque => !options.alpha;

    void ICanvasSurface.Resized(int width, int height)
    {
        if (_disposed)
            return;
        if (_target != null && (_target.Width != Math.Max(1, width) || _target.Height != Math.Max(1, height)))
            _target.Resize(width, height);
        _el.SurfaceChanged();
    }

    /// <summary>Every DOM frame before paint: bring the conversion copy and the content stamp up to date.</summary>
    void ICanvasSurface.BeforePaint()
    {
        if (!_disposed)
            Sync(force: false);
    }

    // ── internals ────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The texture holding the content (before any conversion), its row order, and its version (−1 = unknown).</summary>
    private Texture? Source(out TextureRows rows, out long version)
    {
        if (_ext != null)
        {
            rows = _extRows;
            version = _extRt?.ContentVersion ?? -1;
            return _ext;
        }
        rows = TextureRows.BottomUp;
        version = _target?.ContentVersion ?? -1;
        return _target?.Texture;
    }

    /// <summary>The content is shown through an 8-bit premultiplied copy: straight alpha, or a float texture given to an
    /// <c>Rgba8</c> canvas (the context's own float target is shown as float: its declared storage).</summary>
    private bool NeedsConversion(Texture src)
        => !options.premultipliedAlpha || (_ext != null && src.Type != TexelType.UnsignedByte && options.format == RenderTextureFormat.Rgba8);

    private void Sync(bool force)
    {
        var src = Source(out _, out long ver);
        if (src == null || !Gfx.HasGpu)
            return;
        if (NeedsConversion(src))
        {
            bool sized = _shown != null && _shown.Width == src.Width && _shown.Height == src.Height;
            if (!force && sized && ver >= 0 && ver == _shownVersion)
                return;
            Convert(src);
            _shownVersion = ver;
            // a tracked source: the copy changes only with it (cached layers keep it); an untracked one: drawn live
            if (ver >= 0)
                TextureCache.StampExternal(_shown!.Texture);
            else
                TextureCache.ForgetExternal(_shown!.Texture);
            if (!sized)
                _el.SurfaceChanged();
            return;
        }
        if (ver < 0)
        {
            Unstamp();
            return;
        }   // an untracked texture: volatile (stamp −1)
        if (ReferenceEquals(_stamped, src) && _stampedVersion == ver)
            return;
        if (!ReferenceEquals(_stamped, src))
            Unstamp();
        TextureCache.StampExternal(src);
        _stamped = src;
        _stampedVersion = ver;
    }

    private void Unstamp()
    {
        if (_stamped != null)
            TextureCache.ForgetExternal(_stamped);
        _stamped = null;
        _stampedVersion = long.MinValue;
    }

    private const string ConvertFrag = """
        uniform sampler2D tSrc; uniform float uStraight; out vec4 fragColor;
        void main() {
            // the texel as an 8-bit drawing buffer holds it: clamped (the GPU's float -> unorm write rounds to nearest)
            vec4 c = clamp(texelFetch(tSrc, ivec2(gl_FragCoord.xy), 0), 0.0, 1.0);
            // WebGL premultipliedAlpha: false — an 8-bit straight buffer, premultiplied as the compositor samples it
            if (uStraight > 0.5) { c = floor(c * 255.0 + 0.5) / 255.0; c.rgb *= c.a; }
            fragColor = c;
        }
        """;

    private void Convert(Texture src)
    {
        _convert ??= new FullscreenPass("gpucanvas:convert", ConvertFrag);
        if (_shown == null)
            _shown = new RenderTexture("gpucanvas:shown", src.Width, src.Height, RenderTextureFormat.Rgba8);
        else
            _shown.Resize(src.Width, src.Height);
        _convert.SetTexture("tSrc", src).Set("uStraight", options.premultipliedAlpha ? 0f : 1f).Draw(_shown);
    }

    /// <summary>RGBA floats of a whole texture (row 0 = the texture's row 0), read through a temporary framebuffer.</summary>
    private unsafe float[] ReadTexels(Texture tex)
    {
        if (_ext == null && _target != null && ReferenceEquals(tex, _target.Texture))
            return _target.ReadPixels();
        if (_shown != null && ReferenceEquals(tex, _shown.Texture))
            return _shown.ReadPixels();
        if (_extRt != null && ReferenceEquals(tex, _extRt.Texture))
            return _extRt.ReadPixels();
        var gl = Gfx.Ctx;
        var saved = PassState.Save(gl);
        uint fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, tex.GlHandle, 0);
        var data = new float[tex.Width * tex.Height * 4];
        fixed (float* p = data)
            gl.ReadPixels(0, 0, (uint)tex.Width, (uint)tex.Height, PixelFormat.Rgba, PixelType.Float, p);
        saved.Restore(gl);
        gl.DeleteFramebuffer(fbo);
        return data;
    }
}

public sealed partial class HTMLCanvasElement
{
    /// <summary>[dom-gpu] Give this canvas a GPU drawing buffer — the engine's <c>getContext('webgl')</c>: from now on the DOM
    /// shows <see cref="GpuCanvasContext.target"/> (or a texture passed to <see cref="GpuCanvasContext.setTexture(Texture?, TextureRows)"/>)
    /// in paint order with no CPU copy; <c>width</c> / <c>height</c> size the drawing buffer, CSS sizes the element.
    /// Later calls return the same context (the first call's options stay). The canvas' 2D pixels are released.</summary>
    public GpuCanvasContext getGpuContext(GpuCanvasOptions? options = null)
    {
        if (_surface is GpuCanvasContext g)
            return g;
        if (_surface != null)
            throw new InvalidOperationException("this canvas already shows a WebGL renderer's drawing buffer");
        int w = _canvas.width, h = _canvas.height;
        var ctx = new GpuCanvasContext(this, options ?? new GpuCanvasOptions());
        _surface = ctx;
        _surfW = w;
        _surfH = h;
        _canvas.width = 0;
        _canvas.height = 0;   // (the 2D backing store goes; the version bump repaints the element)
        DOM.OnReplacedContentChanged(this, false);
        return ctx;
    }

    /// <summary>[dom-gpu] The GPU context made by <see cref="getGpuContext"/>, or null.</summary>
    public GpuCanvasContext? gpuContext => _surface as GpuCanvasContext;
}

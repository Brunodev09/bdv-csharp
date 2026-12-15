using System.Numerics;
using BdvEngine.Three.Renderers;
using EMaterial = BdvEngine.Material;
using EMesh = BdvEngine.Mesh;
using ETexture = BdvEngine.Texture;
using NVector3 = System.Numerics.Vector3;
using NQuaternion = System.Numerics.Quaternion;
using GLEnum = Silk.NET.OpenGL.GLEnum;
using EnableCap = Silk.NET.OpenGL.EnableCap;
using DepthFunction = Silk.NET.OpenGL.DepthFunction;
using ClearBufferMask = Silk.NET.OpenGL.ClearBufferMask;

namespace BdvEngine.Three;

/// <summary>three's <c>renderer.shadowMap</c>.</summary>
public class WebGLShadowMap
{
    public bool enabled; public int type = THREE.PCFShadowMap; public bool autoUpdate = true, needsUpdate;
}

/// <summary>three's <c>renderer.info</c> (render.calls is filled with the engine's draw-call count of the last frame).</summary>
public class RendererInfo
{
    public class RenderInfo
    {
        public int calls, triangles, points, lines, frame;
    }
    public class MemoryInfo
    {
        public int geometries, textures;
    }
    /// <summary>One compiled program (three's WebGLProgram fields games read).</summary>
    public sealed class ProgramInfo
    {
        public int id, usedTimes = 1; public string name = "", type = "", cacheKey = "";
    }
    public readonly RenderInfo render = new();
    public readonly MemoryInfo memory = new();
    /// <summary>three's <c>renderer.info.programs</c>: the programs built so far (all renderers share them).</summary>
    public List<ProgramInfo> programs => ProgramSet.Infos();
    public bool autoReset = true;
    public void reset()
    {
        render.calls = 0;
        render.triangles = 0;
    }
}

/// <summary>
/// three.js <c>WebGLRenderer</c> on BdvEngine. <c>render(scene, camera)</c> mirrors the three scene onto the engine
/// (lazily, dirty-tracked) and configures the engine environment from the renderer settings: <see cref="toneMapping"/>
/// (+ exposure) and <see cref="outputColorSpace"/> are applied per material exactly like three when rendering to the
/// screen; <see cref="shadowMap"/> drives the engine's sun shadow map; the clear colour / <c>scene.background</c> the clear.
/// <para>To the screen (no render target): the engine draws the frame — whatever <c>render</c> was called with last.
/// Into a <see cref="WebGLRenderTarget"/> (<see cref="setRenderTarget"/>), or for a renderer made with its own canvas
/// (<c>new WebGLRenderer(new { canvas, alpha = true })</c>): the scene is drawn NOW, synchronously, with three's
/// semantics — linear output into targets (no tone mapping, no sRGB), tone mapping + output encoding into a canvas,
/// <see cref="autoClear"/> / <c>scene.background</c> / <see cref="setClearColor"/> clears, shadows, three's own camera
/// projection (depth textures hold WebGL's window depth).</para>
/// </summary>
public partial class WebGLRenderer
{
    public static WebGLRenderer? Current
    {
        get; internal set;
    }
    /// <summary>The engine world rendered into (set by <see cref="ThreeApp"/>; assign it yourself to use the three layer
    /// inside an ordinary engine Game/Sketch).</summary>
    public World? world;

    /// <summary>three's <c>renderer.domElement</c>: the canvas passed as <c>parameters.canvas</c> (a <see cref="Canvas2D"/> —
    /// <c>ctx.drawImage(renderer.domElement, 0, 0)</c> reads what was rendered), else a stand-in element for the window
    /// (<c>appendChild</c> / <c>style</c> / listeners accepted). Typed <c>dynamic</c> so both spellings port verbatim; a DOM
    /// layer may assign its own element.</summary>
    public dynamic domElement
    {
        get; set;
    }
    public int toneMapping = THREE.NoToneMapping;
    public double toneMappingExposure = 1;
    public string outputColorSpace = THREE.SRGBColorSpace;
    public readonly WebGLShadowMap shadowMap = new();
    public bool autoClear = true, autoClearColor = true, autoClearDepth = true, autoClearStencil = true, sortObjects = true, localClippingEnabled;
    public List<Plane> clippingPlanes = new();
    public readonly RendererInfo info = new();
    public bool antialias;
    /// <summary>[batching] Merge opaque draws that share a program + material (but not a geometry) and shadow casters into
    /// a few draw calls each (<see cref="BdvEngine.WorldEnvironment.AutoBatch"/>): same pixels, a fraction of the draw calls.
    /// On by default (<see cref="DefaultAutoBatch"/>); set false to A/B against the one-by-one path.</summary>
    public bool autoBatch = DefaultAutoBatch;
    /// <summary>[batching] <see cref="autoBatch"/> of new renderers.</summary>
    public static bool DefaultAutoBatch = true;
    /// <summary><c>BDV_THREE_INSTANCING=0</c>: no engine auto-instancing of repeated (geometry, material) pairs in three scenes —
    /// every object draws with three's exact per-object matrices (the reference the automatic batches are pixel-identical to).</summary>
    private static readonly bool NoEngineInstancing = Environment.GetEnvironmentVariable("BDV_THREE_INSTANCING") == "0";
    /// <summary>three's <c>renderer.capabilities</c> (WebGLCapabilities): the values Chrome reports on an Apple M-series Mac
    /// (Metal), including the functions <c>getMaxAnisotropy()</c> and <c>getMaxPrecision(p)</c>.</summary>
    public readonly Dictionary<string, object?> capabilities = new()
    {
        ["isWebGL2"] = true,
        ["maxTextures"] = 16,
        ["precision"] = "highp",
        ["logarithmicDepthBuffer"] = false,
        ["maxVertexTextures"] = 16,
        ["maxTextureSize"] = 16384,
        ["maxCubemapSize"] = 16384,
        ["maxAttributes"] = 16,
        ["maxVertexUniforms"] = 1024,
        ["maxVaryings"] = 30,
        ["maxFragmentUniforms"] = 1024,
        ["maxSamples"] = 4,
        ["vertexTextures"] = true,
        ["getMaxAnisotropy"] = (Func<double>)(() => 16),
        ["getMaxPrecision"] = (Func<object?, string>)(_ => "highp"),
    };
    public readonly Dictionary<string, object?> debug = new() { ["checkShaderErrors"] = true };

    private readonly Color _clearColor = new(0x000000);
    private double _clearAlpha = 1, _pixelRatio = 1;
    private int _width, _height;
    internal Action<double>? _animationLoop;
    // context attributes (three's constructor parameters)
    private readonly Canvas2D? _canvas;
    private readonly bool _alpha, _premultipliedAlpha = true, _depth = true, _stencil;
    /// <summary>The GL clear colour state (three's state.buffers.color.setClear): converted to the output colour space
    /// of the target current when it was set, premultiplied — what a bare <see cref="clear"/> clears to.</summary>
    private float _glClearR, _glClearG, _glClearB, _glClearA = 1;

    /// <summary>A renderer made without a canvas but with <c>alpha: true</c> while another window renderer exists (the game's
    /// own, or ThreeApp's once it has drawn) gets its own offscreen canvas (its <see cref="domElement"/> is a DOM canvas element) instead of taking over the window —
    /// the browser's behaviour for the portrait / preview renderers games create next to their main one. False: every
    /// renderer without a canvas draws to the window (the last one created wins).</summary>
    public static bool OffscreenAlphaRenderers = true;
    /// <summary>[web] Set by <c>BdvEngine.Web.WebApp</c>: the window renderer's <see cref="domElement"/> is a real DOM
    /// <c>&lt;canvas&gt;</c> standing for the window drawing buffer (appendable, sized by CSS, receives pointer / wheel /
    /// keyboard events; the DOM paints the 3D frame in its place). Null: a stand-in element (ThreeApp sketches).</summary>
    internal static Func<WebGLRenderer, BdvEngine.Dom.HTMLCanvasElement>? WindowElementFactory;
    /// <summary>[web] Browser canvases: every renderer created without a canvas while a window renderer exists gets its own
    /// offscreen canvas (in the browser each renderer has its own <c>&lt;canvas&gt;</c>), not only <c>alpha: true</c> ones.</summary>
    internal static bool BrowserCanvases;
    /// <summary>[web] The DOM canvas element standing for the window drawing buffer (see <see cref="WindowElementFactory"/>).</summary>
    internal BdvEngine.Dom.HTMLCanvasElement? _surfaceEl;
    /// <summary>[editor] The DOM element this renderer's pictures show in: the window canvas element, or its own canvas's element
    /// (null: a stand-in, or a canvas no element shows).</summary>
    internal BdvEngine.Dom.Element? DomElementOrNull => _surfaceEl ?? domElement as BdvEngine.Dom.Element;
    /// <summary>[editor] Draws to the window (its drawing buffer is the window canvas), not to a canvas of its own.</summary>
    internal bool IsWindowRenderer => _canvas == null;
    private ETexture? _surfaceTexSeen;
    /// <summary>Renderers with an animation loop (<see cref="setAnimationLoop(Action{double})"/>), in the order they set it.</summary>
    internal static readonly List<WebGLRenderer> _looping = new();
    private readonly bool _preserveDrawingBuffer, _failIfMajorPerformanceCaveat;
    private readonly string _powerPreference = "default";
    private int _renders;
    /// <summary>ThreeApp's own renderer in an app that builds its own (it yields the window to the game's first renderer).</summary>
    internal bool _implicitDefault;
    private double _screenFrameTime = double.NaN;

    /// <summary>three's constructor parameters (an anonymous object, dictionary or JS object literal): <c>canvas</c>
    /// (a <see cref="Canvas2D"/> or a DOM <c>HTMLCanvasElement</c>), <c>alpha</c>, <c>premultipliedAlpha</c>, <c>antialias</c>,
    /// <c>depth</c>, <c>stencil</c>, <c>preserveDrawingBuffer</c> (false: the window drawing buffer starts each frame cleared,
    /// like a WebGL canvas, when <c>autoClear</c> is off), <c>powerPreference</c> / <c>failIfMajorPerformanceCaveat</c> /
    /// <c>precision</c> / <c>logarithmicDepthBuffer</c> (reported by <see cref="getContextAttributes"/> / capabilities).</summary>
    public WebGLRenderer(object? parameters = null)
    {
        object? canvasArg = null;
        foreach (var (name, v) in OptionBag.Pairs(parameters))
        {
            switch (name)
            {
                case "antialias":
                    antialias = Truthy(v);
                    break;
                case "canvas":
                    canvasArg = v;
                    _canvas = v as Canvas2D ?? (v is BdvEngine.Dom.HTMLCanvasElement he ? he.canvas : null);
                    break;
                case "alpha":
                    _alpha = Truthy(v);
                    break;
                case "premultipliedAlpha":
                    _premultipliedAlpha = Truthy(v);
                    break;
                case "depth":
                    _depth = Truthy(v);
                    break;
                case "stencil":
                    _stencil = Truthy(v);
                    break;
                case "preserveDrawingBuffer":
                    _preserveDrawingBuffer = Truthy(v);
                    break;
                case "failIfMajorPerformanceCaveat":
                    _failIfMajorPerformanceCaveat = Truthy(v);
                    break;
                case "powerPreference":
                    _powerPreference = v as string ?? "default";
                    break;
                case "precision":
                    if (v is string pr)
                        capabilities["precision"] = pr;
                    break;
                case "logarithmicDepthBuffer":
                    capabilities["logarithmicDepthBuffer"] = Truthy(v);
                    break;
                case "reversedDepthBuffer":
                    capabilities["reversedDepthBuffer"] = Truthy(v);
                    break;
            }
        }
        world = ThreeApp.Instance?.World;
        if (_alpha)
            _clearAlpha = 0;   // three: clearAlpha = alpha === true ? 0 : 1
        if (_canvas == null && ((_alpha && OffscreenAlphaRenderers) || BrowserCanvases) && Current != null && (!Current._implicitDefault || Current._renders > 0))
        {
            // a second, transparent renderer (portraits, previews): its own 300×150 canvas like a fresh <canvas>
            _canvas = new Canvas2D(300, 150);
            canvasArg = BdvEngine.Dom.HTMLCanvasElement.For(_canvas);
        }
        if (_canvas != null)
        {
            // an offscreen renderer drawing into its own canvas; the window renderer (Current) stays what it was
            domElement = canvasArg is BdvEngine.Dom.HTMLCanvasElement ? canvasArg : _canvas;
            _width = _canvas.width;
            _height = _canvas.height;
        }
        else
        {
            Current = this;
            _width = (int)THREE.window.innerWidth;
            _height = (int)THREE.window.innerHeight;
            if (WindowElementFactory != null)
            {
                _surfaceEl = WindowElementFactory(this);
                domElement = _surfaceEl;
            }
            else
                domElement = new THREE.JsElement();
        }
        SetGlClear(_clearColor, _clearAlpha);
    }

    public void setSize(double width, double height, bool updateStyle = true)
    {
        _width = (int)width;
        _height = (int)height;
        _viewportInit = true;
        _viewport.set(0, 0, width, height);
        _scissor.set(0, 0, width, height);   // three resets both
        if (_canvas != null)
        {
            _canvas.width = (int)Math.Floor(width * _pixelRatio);
            _canvas.height = (int)Math.Floor(height * _pixelRatio);
        }
        if (_surfaceEl != null)
        {
            // three: canvas.width/height = size × pixel ratio, canvas.style.width/height = size + 'px'
            _surfaceEl.width = (int)Math.Floor(width * _pixelRatio);
            _surfaceEl.height = (int)Math.Floor(height * _pixelRatio);
            if (updateStyle)
            {
                _surfaceEl.style.width = JsMath.NumberToString(width) + "px";
                _surfaceEl.style.height = JsMath.NumberToString(height) + "px";
            }
        }
    }
    public Vector2 getSize(Vector2 target) => target.set(_width, _height);
    public void setPixelRatio(double value)
    {
        _pixelRatio = value;
        if (_canvas != null || _surfaceEl != null)
            setSize(_width, _height, false);
    }
    public double getPixelRatio() => _pixelRatio;
    /// <summary>three's drawing-buffer size: this renderer's canvas, else the window framebuffer — or, before the window
    /// exists (a page's setup code), three's <c>floor(size × pixelRatio)</c> rather than 0 × 0.</summary>
    public Vector2 getDrawingBufferSize(Vector2 target)
    {
        var (w, h) = DrawingBufferSize();
        return target.set(w, h);
    }
    public void setDrawingBufferSize(double width, double height, double pixelRatio)
    {
        _pixelRatio = pixelRatio;
        setSize(width, height, false);
    }
    public void setClearColor(Color color, double alpha = 1)
    {
        _clearColor.copy(color);
        _clearAlpha = alpha;
        SetGlClear(_clearColor, _clearAlpha);
    }
    public void setClearColor(int hex, double alpha = 1) => setClearColor(new Color(hex), alpha);
    public void setClearColor(string style, double alpha = 1) => setClearColor(new Color(style), alpha);
    public Color getClearColor(Color target) => target.copy(_clearColor);
    public void setClearAlpha(double a)
    {
        _clearAlpha = a;
        SetGlClear(_clearColor, _clearAlpha);
    }
    public double getClearAlpha() => _clearAlpha;
    public void setAnimationLoop(Action<double>? callback)
    {
        _animationLoop = callback;
        _looping.Remove(this);
        if (LoopsViaRaf)
        {
            // [web] three's WebGLAnimation: the loop is a requestAnimationFrame chain in the page's one rAF queue, so it
            // interleaves with the page's own rAF callbacks exactly like in a browser
            if (callback == null)
            {
                if (_loopRafId >= 0)
                    BdvEngine.Js.JsTimers.cancelAnimationFrame(_loopRafId);
                _loopRafId = -1;
                return;
            }
            if (_loopRafId < 0)
                _loopRafId = BdvEngine.Js.JsTimers.requestAnimationFrame(OnLoopFrame);
            return;
        }
        if (callback != null)
            _looping.Add(this);
    }
    /// <summary>[web] Animation loops run as requestAnimationFrame chains (set by BdvEngine.Web.WebApp).</summary>
    internal static bool LoopsViaRaf;
    /// <summary>[web] When set and false, a loop's frame is skipped (the chain continues): deterministic harnesses.</summary>
    internal static Func<bool>? LoopGate;
    private double _loopRafId = -1;
    private void OnLoopFrame(double time)
    {
        var cb = _animationLoop;
        if (cb == null)
        {
            _loopRafId = -1;
            return;
        }
        _loopRafId = -1;
        if (LoopGate == null || LoopGate())
            cb(time);
        if (_animationLoop != null && _loopRafId < 0)
            _loopRafId = BdvEngine.Js.JsTimers.requestAnimationFrame(OnLoopFrame);
    }
    public void setAnimationLoop(Action? callback) => setAnimationLoop(callback == null ? null : (Action<double>)(_ => callback()));
    /// <summary>The animation-loop callbacks to run this frame (renderers that set one, in that order).</summary>
    internal static Action<double>[] AnimationLoops()
    {
        if (_looping.Count == 0)
            return Array.Empty<Action<double>>();
        var a = new Action<double>[_looping.Count];
        for (int i = 0; i < a.Length; i++)
            a[i] = _looping[i]._animationLoop!;
        return a;
    }
    /// <summary>three's <c>compile(scene, camera, targetScene)</c>: the engine builds programs lazily at their first draw, so
    /// there is nothing to wait for; returns the scene's materials (three's Set).</summary>
    public HashSet<Material> compile(Object3D scene, Camera camera, Scene? targetScene = null)
    {
        var set = new HashSet<Material>();
        scene.traverseVisible(o =>
        {
            switch (o)
            {
                case Mesh me when me.materials != null:
                    foreach (var m in me.materials)
                    if (m != null)
                        set.Add(m);
                    break;
                case Mesh me when me.material != null:
                    set.Add(me.material);
                    break;
                case Points p when p.material != null:
                    set.Add(p.material);
                    break;
                case Line l when l.material != null:
                    set.Add(l.material);
                    break;
                case Sprite s:
                    set.Add(s.material);
                    break;
            }
        });
        return set;
    }
    /// <summary>three's <c>compileAsync(scene, camera, targetScene)</c>: a promise of <paramref name="scene"/> once its programs
    /// are ready — already (programs compile at first use), so it is resolved (its reactions run as microtasks).</summary>
    public BdvEngine.Js.JsPromise<Object3D> compileAsync(Object3D scene, Camera camera, Scene? targetScene = null)
    {
        compile(scene, camera, targetScene);
        return BdvEngine.Js.JsPromise.Resolve(scene);
    }
    private WebGLExtensions? _extensions;
    /// <summary>three's <c>renderer.extensions</c>: <c>has(name)</c> / <c>get(name)</c>.</summary>
    public WebGLExtensions extensions => _extensions ??= new WebGLExtensions(this);
    public void dispose()
    {
        _canvasRT?.dispose();
        _canvasRT = null;
        _screenRT?.dispose();
        _screenRT = null;
    }
    private WebGLRenderingContext? _context;
    /// <summary>A WebGL2-style context over this renderer's drawing buffer: <c>readPixels</c> (from the current render
    /// target, else the canvas / window drawing buffer), <c>drawingBufferWidth/Height</c>, <c>getExtension</c>,
    /// <c>getParameter</c>, the GL constants. Not a full GL binding.</summary>
    public WebGLRenderingContext getContext() => _context ??= new WebGLRenderingContext(this);
    /// <summary>three's <c>getContextAttributes()</c>: the attributes the renderer was created with.</summary>
    public WebGLContextAttributes getContextAttributes() => new()
    {
        alpha = _alpha,
        antialias = antialias,
        depth = _depth,
        stencil = _stencil,
        premultipliedAlpha = _premultipliedAlpha,
        preserveDrawingBuffer = _preserveDrawingBuffer,
        powerPreference = _powerPreference,
        failIfMajorPerformanceCaveat = _failIfMajorPerformanceCaveat,
    };
    public void forceContextLoss()
    {
    }
    public void forceContextRestore()
    {
    }
    private static bool Truthy(object? v) => v switch { null => false, bool b => b, double d => d != 0 && !double.IsNaN(d), int i => i != 0, string str => str.Length > 0, _ => true };

    /// <summary>gl.readPixels on the drawing buffer the context reads: the current target, else this renderer's canvas /
    /// window buffer.</summary>
    internal unsafe void ReadPixels(int x, int y, int width, int height, int format, int type, TypedArray? pixels, int dstOffset)
    {
        if (pixels == null || width <= 0 || height <= 0)
            return;
        var rt = _renderTarget ?? CurrentTarget();
        var gl = Gfx.Ctx;
        gl.GetInteger(GLEnum.ReadFramebufferBinding, out int prevRead);
        uint fbo = 0;
        if (rt != null)
        {
            var gpu = RenderTargetBridge.Get(rt);
            if (gpu == null)
                return;
            fbo = gpu.Fbo;
        }
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, fbo);
        gl.PixelStore(Silk.NET.OpenGL.PixelStoreParameter.PackAlignment, 1);
        var fmt = (Silk.NET.OpenGL.PixelFormat)format;
        int comps = format switch
        {
            0x1903 or 0x1906 => 1,
            0x8227 => 2,
            0x1907 => 3,
            _ => 4
        };
        int n = width * height * comps;
        try
        {
            switch (pixels)
            {
                case Uint8Array u8 when u8.array.Length >= dstOffset + n:
                    fixed (byte* p = &u8.array[dstOffset])
                        gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.UnsignedByte, p);
                    break;
                case Uint8ClampedArray u8c when u8c.array.Length >= dstOffset + n:
                    fixed (byte* p = &u8c.array[dstOffset])
                        gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.UnsignedByte, p);
                    break;
                case Float32Array f32 when f32.array.Length >= dstOffset + n:
                    fixed (float* p = &f32.array[dstOffset])
                        gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.Float, p);
                    break;
                case Uint16Array u16 when u16.array.Length >= dstOffset + n && type == 0x140B:
                    fixed (ushort* p = &u16.array[dstOffset])
                        gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.HalfFloat, p);
                    break;
                default:
                    {
                        var tmp = new float[n];
                        fixed (float* p = tmp)
                            gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.Float, p);
                        bool bytes = type == 0x1401;
                        for (int i = 0; i < n && dstOffset + i < pixels.length; i++)
                            pixels[dstOffset + i] = bytes ? Math.Round(Math.Clamp(tmp[i], 0f, 1f) * 255.0) : tmp[i];
                        break;
                    }
            }
        }
        finally { gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, (uint)prevRead); }
    }
    internal (int w, int h) DrawingBufferSize()
    {
        if (_canvas != null)
            return (_canvas.width, _canvas.height);
        return (Gfx.FramebufferWidth > 0 ? Gfx.FramebufferWidth : (int)Math.Floor(_width * _pixelRatio), Gfx.FramebufferHeight > 0 ? Gfx.FramebufferHeight : (int)Math.Floor(_height * _pixelRatio));
    }
    public void clearColor() => clear(true, false, false);
    public void clearDepth() => clear(false, true, false);
    public void clearStencil() => clear(false, false, true);

    /// <summary>three's <c>renderer.clear(color, depth, stencil)</c>: clears the current render target (or this renderer's own
    /// canvas) now. Clearing the window is the engine's job each frame, so it is a no-op for the window renderer.</summary>
    public void clear(bool color = true, bool depth = true, bool stencil = true)
    {
        var rt = CurrentTarget();
        if (rt == null)
            return;
        var gpu = RenderTargetBridge.Get(rt);
        if (gpu == null)
            return;
        var gl = Gfx.Ctx;
        gl.GetInteger(GLEnum.DrawFramebufferBinding, out int prevFbo);
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, gpu.DrawFbo);
        ClearBound(color, depth, stencil, rt);
        if (gpu.DualDepth)
        {
            gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, gpu.Fbo);
            ClearBound(color, depth, stencil, rt);
        }
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, (uint)prevFbo);
        if (rt == _canvasRT)
            CopyToCanvas(gpu);
        else if (ReferenceEquals(rt, _screenRT))
        {
            PresentScreen();
            SyncSurface();
        }
        else
            AfterTargetWrite(rt, gpu);
    }

    // ── [web] the window drawing buffer as a DOM canvas element ──

    /// <summary>The DOM element repaints when the drawing buffer's texture was (re)allocated (first frame, resize).</summary>
    private void SyncSurface()
    {
        if (_surfaceEl == null || _screenRT == null)
            return;
        var tex = RenderTargetBridge.Get(_screenRT)?.ColorTexture(_screenRT.texture);
        if (!ReferenceEquals(tex, _surfaceTexSeen))
        {
            _surfaceTexSeen = tex;
            _surfaceEl.SurfaceChanged();
        }
    }

    /// <summary>What the DOM paints for <see cref="_surfaceEl"/>: the window drawing buffer, read back for snapshots.</summary>
    internal sealed class WindowSurface : ICanvasSurface
    {
        private readonly WebGLRenderer _r;
        public WindowSurface(WebGLRenderer r)
        {
            _r = r;
        }
        public ETexture? SurfaceTexture(int canvasWidth, int canvasHeight, out float u1, out float v1)
        {
            u1 = v1 = 1;
            var rt = _r._screenRT;
            if (rt == null)
                return null;
            var tex = RenderTargetBridge.Get(rt)?.ColorTexture(rt.texture);
            _r._surfaceTexSeen = tex;
            return tex;
        }
        public unsafe Canvas2D? Snapshot(int canvasWidth, int canvasHeight)
        {
            var rt = _r._screenRT;
            var gpu = rt == null ? null : RenderTargetBridge.Get(rt);
            if (gpu == null)
                return new Canvas2D(Math.Max(0, canvasWidth), Math.Max(0, canvasHeight));   // nothing drawn yet: transparent
            int w = gpu.Width, h = gpu.Height;
            var px = new byte[w * h * 4];
            var gl = Gfx.Ctx;
            gl.GetInteger(GLEnum.ReadFramebufferBinding, out int prevRead);
            gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, gpu.Fbo);
            gl.PixelStore(Silk.NET.OpenGL.PixelStoreParameter.PackAlignment, 1);
            fixed (byte* p = px)
                gl.ReadPixels(0, 0, (uint)w, (uint)h, Silk.NET.OpenGL.PixelFormat.Rgba, Silk.NET.OpenGL.PixelType.UnsignedByte, p);
            gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, (uint)prevRead);
            // GL rows are bottom-up; the drawing buffer is premultiplied (like a WebGL canvas with premultipliedAlpha)
            var c = new Canvas2D(w, h);
            var dst = c.PremultipliedPixels;
            int row = w * 4;
            for (int y = 0; y < h; y++)
                Buffer.BlockCopy(px, (h - 1 - y) * row, dst, y * row, row);
            c.Invalidate();
            return c;
        }
    }

    // ── render targets ──
    internal WebGLRenderTarget? _renderTarget;
    private WebGLRenderTarget? _canvasRT;   // the drawing buffer of a renderer with its own canvas
    public WebGLRenderTarget? getRenderTarget() => _renderTarget;
    /// <summary>three's <c>setRenderTarget(target, activeCubeFace, activeMipmapLevel)</c>; for a <see cref="WebGL3DRenderTarget"/>
    /// <paramref name="activeCubeFace"/> is the slice the following renders / clears write.</summary>
    public void setRenderTarget(WebGLRenderTarget? target, int activeCubeFace = 0, int activeMipmapLevel = 0)
    {
        _renderTarget = target;
        _activeCubeFace = activeCubeFace;
    }
    private int _activeCubeFace;
    public int getActiveCubeFace() => _activeCubeFace;
    /// <summary>[3d] A render / clear into a 3D target drew into its slice-sized attachment: copy it into the active slice.</summary>
    private void AfterTargetWrite(WebGLRenderTarget rt, RenderTargetGpu gpu)
    {
        if (rt is WebGL3DRenderTarget)
            gpu.CopyToLayer(_activeCubeFace);
    }
    public int getActiveMipmapLevel() => 0;

    /// <summary>The target GL work goes to: the current render target, else this renderer's canvas buffer, else null (the
    /// window, drawn by the engine).</summary>
    private WebGLRenderTarget? CurrentTarget()
    {
        if (_renderTarget != null)
            return _renderTarget;
        if (_canvas == null)
        {
            if (screenThroughEngine)
                return null;
            // the window's drawing buffer: rendered like a target (immediately, rasterised like Chrome's canvas), shown by a
            // 1:1 copy the engine draws at the end of the frame
            int sw = Gfx.FramebufferWidth > 0 ? Gfx.FramebufferWidth : (int)Math.Floor(_width * _pixelRatio);
            int sh = Gfx.FramebufferHeight > 0 ? Gfx.FramebufferHeight : (int)Math.Floor(_height * _pixelRatio);
            if (_surfaceEl != null && Gfx.WindowWidth > 0)
            {
                // [web] a DOM canvas element: its CSS size at device resolution (the window size when it fills the window)
                double dpr = Gfx.FramebufferWidth / (double)Gfx.WindowWidth;
                sw = (int)Math.Round(_width * dpr);
                sh = (int)Math.Round(_height * dpr);
            }
            _screenRT ??= new WebGLRenderTarget(Math.Max(1, sw), Math.Max(1, sh), new
            {
                type = THREE.UnsignedByteType,
                depthBuffer = _depth,
                stencilBuffer = true
            });
            _screenRT.setSize(Math.Max(1, sw), Math.Max(1, sh));
            if (!_preserveDrawingBuffer && _screenFrameTime != BdvEngine.Time.Total)
            {
                // a WebGL canvas without preserveDrawingBuffer starts every frame cleared to transparent black
                _screenFrameTime = BdvEngine.Time.Total;
                ClearTo(_screenRT, 0, 0, 0, 0);
            }
            return _screenRT;
        }
        int w = Math.Max(1, _canvas.width), h = Math.Max(1, _canvas.height);
        _canvasRT ??= new WebGLRenderTarget(w, h, new
        {
            type = THREE.UnsignedByteType,
            depthBuffer = _depth,
            stencilBuffer = _stencil
        });
        _canvasRT.setSize(w, h);
        return _canvasRT;
    }

    /// <summary>Opt out of the window drawing buffer: <c>false</c> (default) renders window frames immediately into an
    /// offscreen drawing buffer like a WebGL canvas (several renders per frame composite with <see cref="autoClear"/> =
    /// false, rasterisation matches Chrome's) which the engine copies to the window; <c>true</c> mirrors the scene into the
    /// engine world and lets the engine draw it at the end of the frame (the last render wins) — for three scenes mixed
    /// with engine-native objects in the same World.</summary>
    public bool screenThroughEngine;

    /// <summary>The page colour behind the window canvas (CSS <c>body { background }</c>), null = black. Chrome composites a
    /// WebGL canvas with its alpha over the page even when <c>alpha: false</c>, so a shader writing alpha &lt; 1 shows a
    /// little of it (<c>rgb + page × (1 − a)</c>). Set it to the HTML page's background for exact parity.</summary>
    public Color? pageBackground;
    /// <summary>Default <see cref="pageBackground"/> for every window renderer (a DOM layer may set it from the document).</summary>
    public static Color? DefaultPageBackground;
    private WebGLRenderTarget? _screenRT;
    private bool IsScreenBuffer(WebGLRenderTarget? rt) => rt != null && (ReferenceEquals(rt, _canvasRT) || ReferenceEquals(rt, _screenRT));

    // ── the window copy: a full-screen quad texelFetch-ing the drawing buffer 1:1 (opaque, no conversion) ──
    private Scene? _blitScene;
    private ShaderMaterial? _blitMat;
    private Mesh? _blitQuad;
    private static readonly OrthographicCamera _blitCam = new(-1, 1, 1, -1, 0, 1);
    private void PresentScreen()
    {
        if (_blitScene == null)
        {
            // Chrome composites a WebGL canvas with its drawing buffer's alpha (as premultiplied) over the page, even with
            // alpha: false — pixels a shader wrote with alpha < 1 (Delvehold's emissive mask) pick up the page colour
            _blitMat = new ShaderMaterial
            {
                name = "WindowCopy",
                uniforms = new { tScreen = new { value = (Texture?)null }, uBackdrop = new { value = new Vector3() } },
                vertexShader = "void main() { gl_Position = vec4( position.xy, 0.0, 1.0 ); }",
                fragmentShader = "uniform sampler2D tScreen;\nuniform vec3 uBackdrop;\nvoid main() { vec4 c = texelFetch( tScreen, ivec2( gl_FragCoord.xy ), 0 ); gl_FragColor = vec4( c.rgb + uBackdrop * ( 1.0 - c.a ), 1.0 ); }",
                depthTest = false,
                depthWrite = false,
                toneMapped = false,
            };
            _blitQuad = new Mesh(new PlaneGeometry(2, 2), _blitMat) { name = "WindowCopy", frustumCulled = false };
            _blitScene = new Scene();
            _blitScene.add(_blitQuad);
        }
        // [perf] the drawing buffer is a DOM canvas element and the page's opaque background covers the whole window:
        // the DOM paints the canvas itself, so the copy would be overdrawn entirely
        _blitQuad!.visible = !(_surfaceEl != null && BdvEngine.Dom.DOM.CoversWindow);
        _blitMat!.UniformsObject["tScreen"].value = _screenRT!.texture;
        // the page colour as display (sRGB) values — compositing happens on encoded pixels
        var bd = (Vector3)_blitMat.UniformsObject["uBackdrop"].value!;
        var pc = pageBackground ?? DefaultPageBackground;
        if (pc == null)
            bd.set(0, 0, 0);
        else
        {
            pc.getRGB(_tmpColor, THREE.SRGBColorSpace);
            bd.set(_tmpColor.r, _tmpColor.g, _tmpColor.b);
        }
        Present(_blitScene, _blitCam, toScreen: true, null);
    }

    /// <summary>three's <c>readRenderTargetPixels(rt, x, y, w, h, buffer)</c>: RGBA rows bottom-up (GL order) into
    /// <paramref name="buffer"/> — a Uint8Array for UnsignedByte targets, a Float32Array (any float target) or a Uint16Array
    /// of half floats (HalfFloat targets). [mrt] <paramref name="textureIndex"/>: the attachment of a multiple-render-target
    /// target (three r186's last parameter).</summary>
    public unsafe void readRenderTargetPixels(WebGLRenderTarget renderTarget, int x, int y, int width, int height, TypedArray buffer, int? activeCubeFaceIndex = null, int textureIndex = 0)
    {
        var gpu = RenderTargetBridge.Get(renderTarget);
        if (gpu == null)
            return;
        // three: only reads inside the target
        if (!(x >= 0 && x <= renderTarget.width - width && y >= 0 && y <= renderTarget.height - height))
            return;
        if (textureIndex < 0 || textureIndex >= gpu.Colors.Length)
            return;
        var gl = Gfx.Ctx;
        gl.GetInteger(GLEnum.ReadFramebufferBinding, out int prevRead);
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, gpu.Fbo);
        gl.PixelStore(Silk.NET.OpenGL.PixelStoreParameter.PackAlignment, 1);
        bool mrt = gpu.Colors.Length > 1;
        if (mrt)
            gl.ReadBuffer(Silk.NET.OpenGL.ReadBufferMode.ColorAttachment0 + textureIndex);   // three: _gl.readBuffer(COLOR_ATTACHMENT0 + textureIndex)
        var fmt = gpu.ColorPixelFormats[textureIndex];
        int comps = fmt switch
        {
            Silk.NET.OpenGL.PixelFormat.Red => 1,
            Silk.NET.OpenGL.PixelFormat.RG => 2,
            _ => 4
        };
        int n = width * height * comps;
        switch (buffer)
        {
            case Uint8Array u8 when u8.array.Length >= n:
                fixed (byte* p = u8.array)
                    gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.UnsignedByte, p);
                break;
            case Uint8ClampedArray u8c when u8c.array.Length >= n:
                fixed (byte* p = u8c.array)
                    gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.UnsignedByte, p);
                break;
            case Float32Array f32 when f32.array.Length >= n:
                fixed (float* p = f32.array)
                    gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.Float, p);
                break;
            case Uint16Array u16 when u16.array.Length >= n:
                fixed (ushort* p = u16.array)
                    gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.HalfFloat, p);
                break;
            default:
                {
                    var tmp = new float[n];
                    fixed (float* p = tmp)
                        gl.ReadPixels(x, y, (uint)width, (uint)height, fmt, Silk.NET.OpenGL.PixelType.Float, p);
                    bool bytes = buffer.BYTES_PER_ELEMENT == 1;
                    for (int i = 0; i < Math.Min(n, buffer.length); i++)
                        buffer[i] = bytes ? Math.Round(Math.Clamp(tmp[i], 0f, 1f) * 255.0) : tmp[i];
                    break;
                }
        }
        if (mrt)
            gl.ReadBuffer(Silk.NET.OpenGL.ReadBufferMode.ColorAttachment0);
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, (uint)prevRead);
    }
    /// <summary>three's <c>readRenderTargetPixelsAsync(…)</c>: a promise of <paramref name="buffer"/> filled with the pixels (read
    /// now; the promise is resolved, its reactions run as microtasks).</summary>
    public BdvEngine.Js.JsPromise<TypedArray> readRenderTargetPixelsAsync(WebGLRenderTarget renderTarget, int x, int y, int width, int height, TypedArray buffer, int? activeCubeFaceIndex = null, int textureIndex = 0)
    {
        readRenderTargetPixels(renderTarget, x, y, width, height, buffer, activeCubeFaceIndex, textureIndex);
        return BdvEngine.Js.JsPromise.Resolve(buffer);
    }

    /// <summary>Render <paramref name="scene"/> through <paramref name="camera"/>: into the current render target or this
    /// renderer's canvas right now, or (window renderer, no target) as this frame's picture.</summary>
    public void render(Object3D scene, Camera camera)
    {
        // environments to convert (PMREM) happen first, never inside a render
        EnvMaps.Prepare(this, (scene as Scene)?.environment);
        if (ThreeFrame.Current.ShadowPass == null && _shadowDepth == 0)
        {
            // one walk for the lights of this render (three's projectObject collects them before shadowMap.render): the
            // shadow casters come from it, and the render's PrepareFrame takes it instead of walking the scene again
            _lights.Clear();
            CollectLightsRec(scene, camera);
            _preLightsScene = scene;
            _preLightsCamera = camera;
            RenderShadowMaps(scene, camera);
        }
        _renders++;
        if (ThreeEditorHooks.Enabled)
            ThreeEditorHooks.OnRender(this, scene, camera, _renderTarget);   // [editor] the bridge's view of the page
        var rt = CurrentTarget();
        if (rt != null)
        {
            _rendering++;
            try
            {
                RenderImmediate(scene, camera, rt, screenOutput: IsScreenBuffer(rt));
            }
            finally { _rendering--; }
            FlushDeferredDirect();   // renderBufferDirect calls for other objects made during this render
            if (ReferenceEquals(rt, _screenRT))
            {
                PresentScreen();
                SyncSurface();
            }
            return;
        }
        _rendering++;
        try
        {
            Present(scene, camera, toScreen: true, null);
        }
        finally { _rendering--; }
        if (_rendering == 0)
            _deferredDirect.Clear();   // (the engine draws this one later: no immediate extra draws)
    }

    // ── immediate rendering (targets, own canvas) ─────────────────────────────────────────────────

    private MeshRenderer? _imm;
    /// <summary>The state of one immediate render. A render can start inside another one's sync (three supports it: an
    /// object's onBeforeRender rendering the scene again — Reflector, portals): each nesting depth has its own.</summary>
    private sealed class ImmState
    {
        public readonly WorldEnvironment Env = new();
        public readonly BdvEngine.Camera Cam = new();
        public readonly ThreeFrame Frame = new(), ShadowFrame = new();
        public readonly List<Action> AfterDraw = new();
    }
    /// <summary>Immediate renders in progress (1 while the outermost one syncs its objects and calls their hooks).</summary>
    internal int ImmediateDepth => _immDepth;
    /// <summary>Run <paramref name="a"/> when the immediate render whose hooks are running has drawn (three draws each object
    /// right after its onBeforeRender; the engine draws a render after syncing all of it — a hook that changes state an
    /// enclosing render still draws with restores it through this). Runs now when no render is in progress.</summary>
    internal void AfterCurrentRender(Action a)
    {
        if (_immDepth == 0)
        {
            a();
            return;
        }
        _immStates[_immDepth - 1].AfterDraw.Add(a);
    }
    private readonly List<ImmState> _immStates = new();
    private int _immDepth;
    /// <summary>Renders started so far (a render that sees this change during its own sync re-syncs its objects).</summary>
    private int _immSerial;
    /// <summary>While set, objects' onBeforeRender / onAfterRender and materials' onBeforeRender are not called (a re-sync
    /// of a render whose hooks already ran).</summary>
    internal bool SuppressHooks;

    /// <summary>three's render into a target, synchronously: sync the graph, bind the target, background / autoClear,
    /// shadow pass, opaque + transparent lists, output linear (target) or tone-mapped + encoded (<paramref name="screenOutput"/>:
    /// this renderer's own canvas).</summary>
    private unsafe void RenderImmediate(Object3D scene, Camera camera, WebGLRenderTarget rt, bool screenOutput)
    {
        var gpu = RenderTargetBridge.Get(rt);
        if (gpu == null)
            return;
        var gl = Gfx.Ctx;
        var dbgRhi = DebugRhi ? Gfx.Rhi : null;
        long dbgT = DebugRhi ? System.Diagnostics.Stopwatch.GetTimestamp() : 0, dbgD = dbgRhi?.DrawCount ?? 0, dbgS = dbgRhi?.SubmitCount ?? 0, dbgH = dbgRhi?.HazardFlushes ?? 0;
        long dbgM = dbgRhi?.MultiDrawRanges ?? 0, dbgMd = dbgRhi?.MultiDrawDraws ?? 0;
        int dbgG = GLStats.DrawCalls;
        var prevFrame = ThreeFrame.Current;
        var prevCurrent = Current;
        var prevScene = _scene;
        var prevCamera = _camera;
        while (_immStates.Count <= _immDepth)
            _immStates.Add(new ImmState());
        var st = _immStates[_immDepth];
        _immDepth++;
        int serialAtStart = ++_immSerial;
        var immFrame = _shadowPassReq != null ? st.ShadowFrame : st.Frame;   // a shadow map render keeps its own frame state
        immFrame.ShadowPass = _shadowPassReq;
        ThreeFrame.Current = immFrame;
        Current = this;
        gl.GetInteger(GLEnum.DrawFramebufferBinding, out int prevFbo);
        Span<int> prevViewport = stackalloc int[4];
        gl.GetInteger(GLEnum.Viewport, prevViewport);
        SimObject? immRoot = null;
        var prevPass = RenderStats.Pass;
        long statT0 = RenderStats.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0, statA0 = RenderStats.Enabled ? GC.GetAllocatedBytesForCurrentThread() : 0, statT1 = 0, statA1 = 0;
        if (RenderStats.Enabled)
        {
            RenderStats.Pass = PassLabel(scene, rt);
            if (RenderStats.SnapshotFrameActive && scene is Scene)
                RenderStats.Notes[RenderStats.Pass] = Census(scene, camera);
        }
        try
        {
            _frame++;
            var tf = immFrame;
            var threeScene = scene as Scene;
            PrepareFrame(tf, scene, camera, screenOutput, _canvas != null ? _height : (Gfx.FramebufferHeight > 0 ? Gfx.FramebufferHeight : _height));
            tf.DrawBufferMask = (1 << gpu.Colors.Length) - 1;   // [mrt] the target's draw buffers
            var env = st.Env;
            ConfigureEnvironment(env, camera, tf);
            if (tf.ShadowPass != null)
            {
                // a shadow map render: depth materials only, drawn in the engine's batched order (three draws casters in
                // scene order; depth does not depend on it) — no render-list sorting
                env.Shadows.Enabled = false;
                env.Transparency.ThreeOrder = false;
                env.Transparency.SortOpaque = false;
            }
            env.PostFx.Enabled = false;      // the clears below are three's; no engine sky / post stack here
            env.Sky = System.Numerics.Vector3.Zero;
            SyncCamera(st.Cam, camera);

            var root = Bridge(scene, world).Sim;
            _scene = threeScene;
            _camera = camera;
            SyncRoot(scene, root);
            SyncChildrenOf(scene, root, world, isRoot: true);
            if (_immSerial != serialAtStart)
            {
                // a render ran inside this one's sync (an onBeforeRender rendering the scene into a target: Reflector): it
                // re-synced shared objects with its own camera / programs — sync them again for this render, hooks done
                _scene = threeScene;
                _camera = camera;
                ThreeFrame.Current = immFrame;
                bool sup = SuppressHooks;
                SuppressHooks = true;
                try
                {
                    SyncRoot(scene, root);
                    SyncChildrenOf(scene, root, world, isRoot: true);
                }
                finally { SuppressHooks = sup; }
            }
            if (tf.ShadowPass == null)
                SyncBackground(threeScene, world, root);
            root.RebakeMatrices();

            bool gpuT = BdvEngine.Graphics.GpuPassTimes.Begin();   // [diagnostics] BDV_GPUTIME=1
            gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, gpu.DrawFbo);
            var vp = ApplyViewport(rt);
            if (gpu.Srgb)
                gl.Enable(EnableCap.FramebufferSrgb);
            // WebGLBackground.render: scene.background colour (forced clear) or the clear colour, then autoClear
            // (a shadow map render clears once per map itself: RenderShadowMaps)
            bool forceClear = false;
            if (tf.ShadowPass == null)
            {
                if (threeScene?.background is Color bg)
                {
                    SetGlClear(bg, 1);
                    forceClear = true;
                }
                else if (threeScene?.background == null)
                    SetGlClear(_clearColor, _clearAlpha);
                if (autoClear || forceClear)
                    ClearBound(autoClearColor, autoClearDepth, autoClearStencil, rt);
            }

            gl.Enable(EnableCap.DepthTest);
            gl.DepthFunc(DepthFunction.Lequal);
            _imm ??= new MeshRenderer();
            if (RenderStats.Enabled)
            {
                statT1 = System.Diagnostics.Stopwatch.GetTimestamp();
                statA1 = GC.GetAllocatedBytesForCurrentThread();
            }
            _imm.ProjectionOverride = camera.projectionMatrix.ToNumerics();
            _imm.ViewOverride = camera.matrixWorldInverse.ToNumerics();
            _imm.RenderRoot(root, null, st.Cam, env, Math.Max(1, vp.w), Math.Max(1, vp.h));
            if (gpuT)
            {
                BdvEngine.Graphics.GpuPassTimes.End(PassLabel(scene, rt) + (tf.ShadowPass != null ? " [shadow map]" : "") + (gpu.Samples > 1 ? $" [msaa {gpu.Samples}x]" : ""));
                gpuT = false;
            }
            if (gpu.DualDepth)
            {
                gpuT = BdvEngine.Graphics.GpuPassTimes.Begin();
                // [webgpu] multisampled target with a depth texture: the same draws single-sampled into the target's own
                // framebuffer fill the depth texture (no depth resolve there); its colour is replaced by the MSAA resolve below
                gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, gpu.Fbo);
                ApplyViewport(rt);
                if (autoClear || forceClear)
                    ClearBound(autoClearColor, autoClearDepth, autoClearStencil, rt);
                gl.Enable(EnableCap.DepthTest);
                gl.DepthFunc(DepthFunction.Lequal);
                var p0 = _imm.ProjectionOverride!.Value;
                var (jx, jy) = MsaaDepthJitter;
                var jitter = System.Numerics.Matrix4x4.Identity;
                jitter.M41 = (float)(2 * jx / Math.Max(1, vp.w));
                jitter.M42 = (float)(2 * jy / Math.Max(1, vp.h));
                _imm.ProjectionOverride = p0 * jitter;
                _imm.RenderRoot(root, null, st.Cam, env, Math.Max(1, vp.w), Math.Max(1, vp.h));
                _imm.ProjectionOverride = p0;
                gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, gpu.DrawFbo);
                if (gpuT)
                {
                    BdvEngine.Graphics.GpuPassTimes.End(PassLabel(scene, rt) + " [single-sampled depth redraw]");
                    gpuT = false;
                }
            }
            if (gpu.Srgb)
                gl.Disable(EnableCap.FramebufferSrgb);
            gl.Disable(EnableCap.ScissorTest);
            gpuT = gpu.Samples > 1 && BdvEngine.Graphics.GpuPassTimes.Begin();
            gpu.Resolve();   // [msaa] three resolves a multisampled target at the end of every render
            if (gpuT)
                BdvEngine.Graphics.GpuPassTimes.End("msaa resolve " + PassLabel(scene, rt));
            gpu.AfterRender(rt);
            // callbacks registered by this render's hooks for when it has drawn (Reflector: give back the outer pass's state)
            var after = st.AfterDraw;
            for (int i = after.Count - 1; i >= 0; i--)
                after[i]();
            after.Clear();
            info.render.frame = _frame;
            immRoot = root;
        }
        finally
        {
            if (RenderStats.Enabled && statT1 != 0)
            {
                long t2 = System.Diagnostics.Stopwatch.GetTimestamp(), a2 = GC.GetAllocatedBytesForCurrentThread();
                RenderStats.Section("three.sync", System.Diagnostics.Stopwatch.GetElapsedTime(statT0, statT1).TotalMilliseconds);
                RenderStats.Section("three.draw", System.Diagnostics.Stopwatch.GetElapsedTime(statT1, t2).TotalMilliseconds);
                RenderStats.Section("allocKB.three.sync", (statA1 - statA0) / 1024.0);
                RenderStats.Section("allocKB.three.draw", (a2 - statA1) / 1024.0);
                RenderStats.Section("three.renders", 1);
            }
            RenderStats.Pass = prevPass;
            gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, (uint)prevFbo);
            gl.Viewport(prevViewport[0], prevViewport[1], (uint)prevViewport[2], (uint)prevViewport[3]);
            ThreeFrame.Current = prevFrame;
            Current = prevCurrent;
            _scene = prevScene;
            _camera = prevCamera;
            _immDepth--;
        }
        if (rt == _canvasRT)
            CopyToCanvas(gpu);
        else
            AfterTargetWrite(rt, gpu);
        if (immRoot != null)
            RestoreScreenSync(immRoot);
        if (DebugRhi)
            System.Console.WriteLine($"[three-rhi] {PassLabel(scene, rt)}: {System.Diagnostics.Stopwatch.GetElapsedTime(dbgT).TotalMilliseconds:F2} ms, engine draws {GLStats.DrawCalls - dbgG}"
                + (dbgRhi == null ? "" : $", webgpu draws {dbgRhi.DrawCount - dbgD} (multi-draw {dbgRhi.MultiDrawRanges - dbgM} ranges -> {dbgRhi.MultiDrawDraws - dbgMd} draws), submits {dbgRhi.SubmitCount - dbgS}, hazard flushes {dbgRhi.HazardFlushes - dbgH}"));
    }
    /// <summary>[webgpu] The single-sampled depth render of a multisampled target is shifted (pixels, in the axes of the
    /// projection) so that each pixel centre samples where MSAA sample 0 lies (Metal's standard 4× pattern: (0.375, 0.125)
    /// from the pixel's top-left) — the sample WebGL's depth resolve (a blit, as in Chrome on Metal) keeps. Measured: the
    /// ink-from-depth test page then matches Chrome to mean |Δ| 0.001 (unshifted: 0.30).</summary>
    private static readonly (double x, double y) MsaaDepthJitter = (0.125, 0.375);
    /// <summary><c>BDV_THREE_RHISTATS=1</c>: per immediate render, CPU time and the engine draw calls (GLStats, both backends);
    /// [webgpu] plus the WebGPU draws / merged multi-draw ranges / submits it caused.</summary>
    private static readonly bool DebugRhi = Environment.GetEnvironmentVariable("BDV_THREE_RHISTATS") == "1";

    /// <summary>[stats] What a scene holds (visible objects by kind).</summary>
    private static string Census(Object3D scene, Camera camera)
    {
        int meshes = 0, imesh = 0, imeshInst = 0, skinned = 0, other = 0, hiddenLayers = 0;
        void Walk(Object3D o)
        {
            if (!o.visible)
                return;
            if (o.GeometryOrNull != null && !o.layers.test(camera.layers))
                hiddenLayers++;
            else if (o is InstancedMesh im)
            {
                imesh++;
                imeshInst += im.count;
            }
            else if (o is SkinnedMesh)
                skinned++;
            else if (o is Mesh)
                meshes++;
            else if (o.GeometryOrNull != null)
                other++;
            foreach (var c in o.children)
                Walk(c);
        }
        Walk(scene);
        // the engine mirror: instanced components reachable from the scene's node, and those whose three object is not in the scene
        int comps = 0, compInst = 0, orphan = 0, dupes = 0;
        var seen = new HashSet<object>();
        var orphanNames = new List<string>();
        void WalkSim(SimObject so)
        {
            if (!so.Visible)
                return;
            foreach (var c in so.Components)
                if (c is InstancedMeshComponent imc)
                {
                    comps++;
                    compInst += imc.Count;
                    if (imc.Tag is Object3D t)
                    {
                        if (!seen.Add(imc))
                            dupes++;
                        var r = t;
                        while (r.parent != null)
                            r = r.parent;
                        if (!ReferenceEquals(r, scene))
                        {
                            orphan++;
                            if (orphanNames.Count < 6)
                                orphanNames.Add($"{t.name}#{t.id}");
                        }
                        else if (!ReferenceEquals(t._bridge?.Sim, so))
                        {
                            orphan++;
                            if (orphanNames.Count < 6)
                                orphanNames.Add($"stale:{t.name}#{t.id}");
                        }
                    }
                }
            foreach (var ch in so.Children)
                WalkSim(ch);
        }
        if (scene._bridge != null)
            WalkSim(scene._bridge.Sim);
        return $"meshes {meshes}, imesh {imesh} ({imeshInst} instances), skinned {skinned}, other {other}, layer-hidden {hiddenLayers}; engine imesh components {comps} ({compInst} instances), orphans {orphan} [{string.Join(' ', orphanNames)}], dupes {dupes}";
    }

    /// <summary>[stats] A readable name for one render: target (window / canvas / size + texture type) ← what was rendered.</summary>
    private string PassLabel(Object3D scene, WebGLRenderTarget rt)
    {
        string target = ReferenceEquals(rt, _screenRT) ? "window" : ReferenceEquals(rt, _canvasRT) ? "canvas"
            : $"rt {rt.width}x{rt.height}{(rt.depthTexture != null ? "+depth" : "")}";
        string what = scene is Scene sc ? $"{(sc.name.Length > 0 ? sc.name : "Scene")}({sc.children.Count})"
            : scene is Mesh m ? $"{scene.type}:{(m.material?.name is { Length: > 0 } n ? n : m.material?.type)}" : scene.type;
        return target + " <- " + what;
    }

    /// <summary>Set the GL clear colour state like three's background.setClear: <paramref name="color"/> converted to the
    /// colour space of what is being drawn (the output space for the window / own canvas, linear for targets),
    /// premultiplied by alpha when the context is premultiplied.</summary>
    private void SetGlClear(Color color, double alpha)
    {
        var c = color.getRGB(_tmpColor, CurrentTarget() is { } t && !IsScreenBuffer(t) ? THREE.LinearSRGBColorSpace : outputColorSpace);
        double k = _premultipliedAlpha ? alpha : 1;
        _glClearR = (float)(c.r * k);
        _glClearG = (float)(c.g * k);
        _glClearB = (float)(c.b * k);
        _glClearA = (float)alpha;
    }

    /// <summary>glClear on the bound framebuffer with masks forced writable (three's background.render does the same).</summary>
    // ── viewport / scissor (three: the renderer's own × pixel ratio for the window / canvas, the target's for a target) ──
    private readonly Vector4 _viewport = new(), _scissor = new();
    private bool _scissorTest, _viewportInit;
    private void InitViewport()
    {
        if (_viewportInit)
            return;
        _viewportInit = true;
        _viewport.set(0, 0, _width, _height);
        _scissor.set(0, 0, _width, _height);
    }
    public void setViewport(double x, double y, double width, double height)
    {
        InitViewport();
        _viewport.set(x, y, width, height);
    }
    public void setViewport(Vector4 v) => setViewport(v.x, v.y, v.z, v.w);
    public Vector4 getViewport(Vector4 target)
    {
        InitViewport();
        return target.copy(_viewport);
    }
    public void setScissor(double x, double y, double width, double height)
    {
        InitViewport();
        _scissor.set(x, y, width, height);
    }
    public void setScissor(Vector4 v) => setScissor(v.x, v.y, v.z, v.w);
    public Vector4 getScissor(Vector4 target)
    {
        InitViewport();
        return target.copy(_scissor);
    }
    public void setScissorTest(bool boolean) => _scissorTest = boolean;
    public bool getScissorTest() => _scissorTest;
    /// <summary>three's <c>getCurrentViewport</c>: the viewport of the current target in its pixels.</summary>
    public Vector4 getCurrentViewport(Vector4 target)
    {
        var rt = CurrentTarget();
        if (rt == null)
        {
            InitViewport();
            return target.copy(_viewport).multiplyScalar(_pixelRatio).floor();
        }
        var (x, y, w, h) = Rect(rt, scissor: false);
        return target.set(x, y, w, h);
    }

    private (int x, int y, int w, int h) Rect(WebGLRenderTarget rt, bool scissor)
    {
        if (!IsScreenBuffer(rt))
        {
            var v = scissor ? rt.scissor : rt.viewport;
            return ((int)v.x, (int)v.y, (int)v.z, (int)v.w);
        }
        InitViewport();
        // the drawing buffer is (CSS size × pixel ratio); a renderer whose viewport was never set covers all of it
        double k = rt.width / Math.Max(1.0, _width);
        var r = scissor ? _scissor : _viewport;
        return ((int)Math.Floor(r.x * k), (int)Math.Floor(r.y * k), (int)Math.Floor(r.z * k), (int)Math.Floor(r.w * k));
    }

    /// <summary>Viewport (+ scissor when the test is on) of <paramref name="rt"/> on the bound framebuffer.</summary>
    private (int x, int y, int w, int h) ApplyViewport(WebGLRenderTarget rt)
    {
        var gl = Gfx.Ctx;
        var vp = Rect(rt, scissor: false);
        gl.Viewport(vp.x, vp.y, (uint)Math.Max(0, vp.w), (uint)Math.Max(0, vp.h));
        bool test = IsScreenBuffer(rt) ? _scissorTest : rt.scissorTest;
        if (test)
        {
            var sc = Rect(rt, scissor: true);
            gl.Enable(EnableCap.ScissorTest);
            gl.Scissor(sc.x, sc.y, (uint)Math.Max(0, sc.w), (uint)Math.Max(0, sc.h));
        }
        else
            gl.Disable(EnableCap.ScissorTest);
        return vp;
    }

    private void ClearBound(bool color, bool depth, bool stencil, WebGLRenderTarget rt)
    {
        var gl = Gfx.Ctx;
        ApplyViewport(rt);
        uint bits = 0;
        if (color)
        {
            gl.ColorMask(true, true, true, true);
            gl.ClearColor(_glClearR, _glClearG, _glClearB, _glClearA);
            bits |= (uint)ClearBufferMask.ColorBufferBit;
        }
        if (depth)
        {
            gl.DepthMask(true);
            gl.ClearDepth(1.0);
            bits |= (uint)ClearBufferMask.DepthBufferBit;
        }
        if (stencil)
        {
            gl.StencilMask(0xff);
            gl.ClearStencil(0);
            bits |= (uint)ClearBufferMask.StencilBufferBit;
        }
        if (bits != 0)
            gl.Clear(bits);
        gl.Disable(EnableCap.ScissorTest);
    }

    private void ClearTo(WebGLRenderTarget rt, float r, float g, float b, float a)
    {
        var gpu = RenderTargetBridge.Get(rt);
        if (gpu == null)
            return;
        var gl = Gfx.Ctx;
        gl.GetInteger(GLEnum.DrawFramebufferBinding, out int prevFbo);
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, gpu.Fbo);
        gl.Disable(EnableCap.ScissorTest);
        gl.Viewport(0, 0, (uint)gpu.Width, (uint)gpu.Height);
        gl.ColorMask(true, true, true, true);
        gl.DepthMask(true);
        gl.StencilMask(0xff);
        gl.ClearColor(r, g, b, a);
        gl.ClearDepth(1.0);
        gl.ClearStencil(0);
        gl.Clear((uint)(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit | ClearBufferMask.StencilBufferBit));
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, (uint)prevFbo);
    }

    /// <summary>preserveDrawingBuffer: the canvas holds what was drawn — copy the drawing buffer (premultiplied, like a
    /// WebGL canvas) into the Canvas2D's backing store so <c>drawImage(renderer.domElement)</c> / <c>getImageData</c> see it.</summary>
    private unsafe void CopyToCanvas(RenderTargetGpu gpu)
    {
        var c = _canvas!;
        int w = Math.Min(c.width, gpu.Width), h = Math.Min(c.height, gpu.Height);
        if (w <= 0 || h <= 0)
            return;
        var gl = Gfx.Ctx;
        _readback = _readback != null && _readback.Length >= w * h * 4 ? _readback : new byte[w * h * 4];
        gl.GetInteger(GLEnum.ReadFramebufferBinding, out int prevRead);
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, gpu.Fbo);
        gl.PixelStore(Silk.NET.OpenGL.PixelStoreParameter.PackAlignment, 1);
        fixed (byte* p = _readback)
            gl.ReadPixels(0, 0, (uint)w, (uint)h, Silk.NET.OpenGL.PixelFormat.Rgba, Silk.NET.OpenGL.PixelType.UnsignedByte, p);
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, (uint)prevRead);
        var dst = c.PremultipliedPixels;
        int cw = c.width, row = w * 4;
        for (int y = 0; y < h; y++)
        {
            _readback.AsSpan((h - 1 - y) * row, row).CopyTo(dst.AsSpan(y * cw * 4, row));
            if (!_alpha)
            for (int i = y * cw * 4 + 3, e = i + row; i < e; i += 4)
                dst[i] = 255;
        }
        c.Invalidate();
    }
    private byte[]? _readback;

    // ── sync ─────────────────────────────────────────────────────────────────────────────────────

    private SimObject? _attachedRoot;

    /// <summary>[framework] Where the picture's engine objects go: null (default) = the world's root; a game scene's
    /// container for <c>scene.UseThree()</c>, so pausing, hiding and stopping the scene apply to them.</summary>
    internal SimObject? AttachParent;

    /// <summary>[framework] Take the picture's engine objects out of the world (the scene that showed it
    /// stopped).</summary>
    internal void DetachFromWorld()
    {
        if (_attachedRoot == null)
            return;
        (AttachParent ?? _attachedRoot.Parent)?.RemoveChild(_attachedRoot);
        _attachedRoot = null;
        _lastPresent = null;
    }

    private int _frame;

    /// <summary>Composer output settings (bloom / tonemap / encode) applied to the engine post stack.</summary>
    internal sealed class PostSettings
    {
        public bool Bloom; public double BloomStrength, BloomRadius, BloomThreshold;
        public bool Output = true;   // OutputPass present: tonemap + sRGB
        public readonly List<BdvEngine.PostPass> Passes = new();   // ShaderPasses, in order
    }

    internal void Present(Object3D scene, Camera camera, bool toScreen, PostSettings? post)
    {
        var w = world ?? ThreeApp.Instance?.World ?? throw new InvalidOperationException("WebGLRenderer: no engine World — run inside ThreeApp.Run or set renderer.world.");
        Current = this;
        _frame++;
        var tf = ThreeFrame.Current;
        var threeScene = scene as Scene;
        PrepareFrame(tf, scene, camera, toScreen, Gfx.FramebufferHeight > 0 ? Gfx.FramebufferHeight : _height);

        // ── environment ──
        var env = w.Environment;
        ConfigureEnvironment(env, camera, tf);
        ConfigureOutput(env, threeScene, toScreen, post);

        // ── camera ──
        SyncCamera(w.Camera, camera);

        // ── graph ──
        var root = Bridge(scene, w).Sim;
        if (!ReferenceEquals(_attachedRoot, root))
        {
            var parent = AttachParent ?? w.Scene.Root;   // [framework] a game scene's own container
            if (_attachedRoot != null)
                parent.RemoveChild(_attachedRoot);
            if (root.Parent != parent)
                parent.AddChild(root);
            _attachedRoot = root;
        }
        _scene = threeScene;
        _camera = camera;
        SyncRoot(scene, root);
        SyncChildrenOf(scene, root, w, isRoot: true);
        SyncBackground(threeScene, w, root);

        info.render.frame = _frame;
        info.render.calls = GLStats.DrawCalls;
        _lastPresent = (scene, camera, toScreen, post);
        _lastPresentTime = BdvEngine.Time.Total;
    }
    private (Object3D scene, Camera camera, bool toScreen, PostSettings? post)? _lastPresent;
    private double _lastPresentTime = double.NaN;

    /// <summary>A render into a target that re-synced nodes of the scene shown on screen this frame (the same scene through
    /// another camera, after the screen render) left them on the target's programs: sync the screen picture again.</summary>
    private void RestoreScreenSync(SimObject immRoot)
    {
        // only when the screen render already happened this tick (a target rendered before it is synced over anyway)
        if (_lastPresent is not { } lp || _attachedRoot == null || _lastPresentTime != BdvEngine.Time.Total)
            return;
        for (var n = immRoot; n != null; n = n.Parent)
            if (ReferenceEquals(n, _attachedRoot))
            {
                Present(lp.scene, lp.camera, lp.toScreen, lp.post);
                return;
            }
    }

    /// <summary>Frame state of one render (three's per-render setup): matrices, output, fog, clipping, lights.</summary>
    private void PrepareFrame(ThreeFrame tf, Object3D scene, Camera camera, bool toScreen, int drawingBufferHeight)
    {
        tf.Frame = _frame;
        tf.Camera = camera;
        var threeScene = scene as Scene;
        // three: scene.updateMatrixWorld(); camera.updateMatrixWorld() when it has no parent. A shadow map is rendered inside
        // render() after that (WebGLShadowMap.render walks the scene as it is): no second scene walk per shadow face
        bool shadowPass = tf.ShadowPass != null;
        if (!shadowPass && scene.matrixWorldAutoUpdate)
            scene.updateMatrixWorld();
        if (camera.parent == null && camera.matrixWorldAutoUpdate)
            camera.updateMatrixWorld();
        tf.UpdateViewFrustum(camera);

        tf.ToScreen = toScreen;
        tf.ToneMapping = toneMapping;
        tf.ToneMappingExposure = toneMappingExposure;
        tf.OutputColorSpace = outputColorSpace;
        tf.PixelRatio = _canvas != null ? _pixelRatio : Gfx.WindowWidth > 0 ? (double)Gfx.FramebufferWidth / Gfx.WindowWidth : _pixelRatio;
        tf.DrawingBufferHeight = drawingBufferHeight;
        tf.Fog = threeScene?.fog;
        tf.EnvironmentSource = threeScene?.environment;
        tf.Environment = EnvMaps.Get(threeScene?.environment);
        tf.EnvironmentIntensity = threeScene?.environmentIntensity ?? 1;
        if (threeScene != null)
            tf.EnvironmentRotation.copy(threeScene.environmentRotation);
        else
            tf.EnvironmentRotation.set(0, 0, 0);
        if (tf.Fog != null)
        {
            var fc = toScreen ? tf.Fog.color.getRGB(_tmpColor, outputColorSpace) : _tmpColor.copy(tf.Fog.color);
            tf.FogColorUniform = new NVector3((float)fc.r, (float)fc.g, (float)fc.b);
        }
        tf.ClippingPlanes.Clear();
        tf.ClippingPlanes.AddRange(clippingPlanes);
        tf.LocalClippingEnabled = localClippingEnabled;
        // (depth / distance materials read no lights: a shadow map render keeps no light lists — no scene walk per face)
        if (!shadowPass)
            CollectLights(scene, camera, tf);
        else
        {
            tf.ShadowMapEnabled = shadowMap.enabled;
            tf.ShadowMapType = shadowMap.type == THREE.PCFSoftShadowMap ? THREE.PCFShadowMap : shadowMap.type;
        }
        tf.UpdateProgramState();
    }

    /// <summary>The engine environment three's renderer implies: no engine ambient / sky / fog / toon, three's alpha and
    /// sorting rules, the shadow map of the first shadow-casting DirectionalLight.</summary>
    private void ConfigureEnvironment(WorldEnvironment env, Camera camera, ThreeFrame tf)
    {
        env.SkyGradient.Enabled = false;
        env.Fog.Enabled = false;
        env.Ambient = NVector3.Zero;
        env.AmbientGround = null;
        env.AmbientCube = null;
        env.Reflections.Intensity = 0;
        env.ToonBands = 0;
        env.Sun.Color = NVector3.Zero;
        env.Culling = true;
        env.Instancing = !NoEngineInstancing;   // (BDV_THREE_INSTANCING=0: every object on its own, three's exact per-object path)
        env.Transparency.ThreeAlpha = true;    // blendFuncSeparate like three (alpha channel of snapshots / canvases)
        env.Transparency.SortSkinned = true;   // translucent SkinnedMeshes sort with the other transparent objects
        env.Transparency.SortOpaque = true;    // opaque renderOrder (occluders / colorWrite = false masks first)
        env.Transparency.ThreeOrder = true;    // three's render lists: material id / z / object id order (coplanar winners)
        env.FlipMirrored = true;               // three's setFlipSided: mirrored world matrices swap their front face
        env.AutoBatch = autoBatch;             // [batching]
        ConfigureShadows(env, camera, tf);
    }

    /// <summary>The render root itself when it is not a Scene (three renders any Object3D: FullScreenQuad renders a bare
    /// Mesh): its transform and, when it is drawable, its draws. A Scene root keeps the identity transform.</summary>
    private void SyncRoot(Object3D o, SimObject sim)
    {
        var t = sim.Transform;
        // a Scene normally sits at the origin; one with its own transform (RoomEnvironment: position.y = -3.5) moves its
        // whole content like in three
        if (o is Scene && IsIdentity(o.matrixWorld) && t.Position == System.Numerics.Vector3.Zero && t.Scale == System.Numerics.Vector3.One
            && (!t.UseOrientation || t.Orientation == System.Numerics.Quaternion.Identity))
            return;
        t.UseOrientation = true;
        // a detached root carries its whole world transform; one that is also part of a synced tree keeps its local one
        // (its engine parent supplies the rest)
        (sim.Parent == null ? o.matrixWorld : o.matrix).decompose(_dp, _dq, _ds);
        t.Position = _dp.ToNumerics();
        t.Orientation = _dq.ToNumerics();
        t.Scale = _ds.ToNumerics();
        sim.Visible = o.visible;
        if (o.GeometryOrNull != null)
            Bridge(o, world).SyncDrawable(this, o.visible && (_camera == null || o.layers.test(_camera.layers)), world);
    }

    private static bool IsIdentity(Matrix4 m)
    {
        var e = m.elements;
        return e[0] == 1 && e[1] == 0 && e[2] == 0 && e[3] == 0 && e[4] == 0 && e[5] == 1 && e[6] == 0 && e[7] == 0
            && e[8] == 0 && e[9] == 0 && e[10] == 1 && e[11] == 0 && e[12] == 0 && e[13] == 0 && e[14] == 0 && e[15] == 1;
    }

    private Scene? _scene;
    private Camera? _camera;
    private static readonly Color _tmpColor = new();
    private static int _fallbackIds = -1_000_000;

    /// <summary>The engine mirror of <paramref name="o"/> for the current render: the colour tree, or (a shadow-map render) the
    /// shadow tree.</summary>
    private static NodeBridge Bridge(Object3D o, World? w)
    {
        if (ThreeFrame.Current.ShadowPass != null)
            return o._shadowBridge ??= new NodeBridge(o, new SimObject(NextId(w), (string.IsNullOrEmpty(o.name) ? o.type : o.name) + "#shadow"), shadow: true);
        if (o._bridge == null)
            o._bridge = new NodeBridge(o, new SimObject(NextId(w), string.IsNullOrEmpty(o.name) ? o.type : o.name));
        return o._bridge;
    }
    private static NodeBridge? BridgeOrNull(Object3D o) => ThreeFrame.Current.ShadowPass != null ? o._shadowBridge : o._bridge;
    /// <summary>Engine object id for a bridge node (renderers without a World — offscreen canvas renderers in a plain
    /// program — use a private negative range).</summary>
    internal static int NextId(World? w) => w?.NextId() ?? System.Threading.Interlocked.Decrement(ref _fallbackIds);

    // ── lights ──

    private readonly List<Light> _lights = new();
    /// <summary>The scene / camera whose lights <see cref="_lights"/> holds from render()'s walk (taken by the next PrepareFrame
    /// of that render).</summary>
    private Object3D? _preLightsScene;
    private Camera? _preLightsCamera;
    private void CollectLights(Object3D scene, Camera camera, ThreeFrame tf)
    {
        if (!ReferenceEquals(_preLightsScene, scene) || !ReferenceEquals(_preLightsCamera, camera))
        {
            _lights.Clear();
            CollectLightsRec(scene, camera);
        }
        _preLightsScene = null;
        _preLightsCamera = null;
        // three: shadow casters (and textured spots) first
        _lights.Sort((a, b) => (CastsShadow(b) ? 1 : 0).CompareTo(CastsShadow(a) ? 1 : 0));
        tf.Ambient = NVector3.Zero;
        tf.Dir.Clear();
        tf.Point.Clear();
        tf.Spot.Clear();
        tf.Hemi.Clear();
        tf.Sun.Clear();
        tf.SunShadows.Clear();
        tf.PointShadows.Clear();
        tf.NumDirShadows = 0;
        tf.ShadowMapEnabled = shadowMap.enabled;
        tf.ShadowMapType = shadowMap.type == THREE.PCFSoftShadowMap ? THREE.PCFShadowMap : shadowMap.type;
        _shadowLight = null;
        foreach (var l in _lights)
        {
            var c = new NVector3((float)(l.color.r * l.intensity), (float)(l.color.g * l.intensity), (float)(l.color.b * l.intensity));
            switch (l)
            {
                case AmbientLight:
                    tf.Ambient += c;
                    break;
                case HemisphereLight h:
                    {
                        var dir = NVector3.Normalize(l.matrixWorld.ToNumerics().Translation);   // three: setFromMatrixPosition(light.matrixWorld).normalize()
                        var g = new NVector3((float)(h.groundColor.r * l.intensity), (float)(h.groundColor.g * l.intensity), (float)(h.groundColor.b * l.intensity));
                        tf.Hemi.Add((dir, c, g));
                        break;
                    }
                case DirectionalLight d:
                    {
                        var pos = d.matrixWorld.ToNumerics().Translation;
                        var tgt = d.target.matrixWorld.ToNumerics().Translation;
                        var dir = pos - tgt;
                        dir = dir.LengthSquared() > 0 ? NVector3.Normalize(dir) : NVector3.UnitY;
                        if (d.castShadow && shadowMap.enabled && _shadowLight == null)
                        {
                            _shadowLight = d;
                            tf.NumDirShadows = 1;
                            tf.ShadowIntensity = d.shadow.intensity;
                            tf.ShadowBias = d.shadow.bias;
                            tf.ShadowNormalBias = d.shadow.normalBias;
                            tf.ShadowRadius = d.shadow.radius;
                        }
                        tf.Dir.Add((dir, c));
                        break;
                    }
                case SunLight sun:
                    {
                        // three: direction = the light's position (it shines toward the origin), normalised in setupView
                        var dir = sun.matrixWorld.ToNumerics().Translation;
                        dir = dir.LengthSquared() > 0 ? NVector3.Normalize(dir) : NVector3.UnitY;
                        if (sun.castShadow)
                            tf.SunShadows.Add(SunShadowFor(sun));
                        tf.Sun.Add((dir, c));
                        break;
                    }
                case PointLight p:
                    if (p.castShadow)
                        tf.PointShadows.Add(PointShadowFor(p));
                    tf.Point.Add((p.matrixWorld.ToNumerics().Translation, c, p.distance, p.decay));
                    break;
                case SpotLight s:
                    {
                        var pos = s.matrixWorld.ToNumerics().Translation;
                        var dir = pos - s.target.matrixWorld.ToNumerics().Translation;
                        dir = dir.LengthSquared() > 0 ? NVector3.Normalize(dir) : NVector3.UnitY;
                        tf.Spot.Add((pos, dir, c, s.distance, s.decay, Math.Cos(s.angle), Math.Cos(s.angle * (1 - s.penumbra))));
                        break;
                    }
            }
        }
    }
    /// <summary>three's shadowCastingAndTexturingLightsFirst: shadow casters first.</summary>
    private static bool CastsShadow(Light l) => l.castShadow && l is DirectionalLight or SunLight or PointLight;
    private void CollectLightsRec(Object3D o, Camera camera)
    {
        if (!o.visible)
            return;
        if (o.isLight)   // (one virtual call instead of three failed type tests per object: this walks every render)
        {
            if (o is Light l && o.layers.test(camera.layers))
                _lights.Add(l);
            if (o is DirectionalLight dl && dl.target.parent == null)
                dl.target.updateMatrixWorld();
            if (o is SpotLight sl && sl.target.parent == null)
                sl.target.updateMatrixWorld();
        }
        var ch = o.children;
        for (int i = 0; i < ch.Count; i++)
            CollectLightsRec(ch[i], camera);
    }

    private DirectionalLight? _shadowLight;
    private void ConfigureShadows(WorldEnvironment env, Camera camera, ThreeFrame tf)
    {
        var sh = env.Shadows;
        var d = _shadowLight;
        sh.Enabled = d != null;
        if (d == null)
            return;
        var pos = d.matrixWorld.ToNumerics().Translation;
        var tgt = d.target.matrixWorld.ToNumerics().Translation;
        var travel = tgt - pos;
        var dir = travel.LengthSquared() > 0 ? NVector3.Normalize(travel) : -NVector3.UnitY;
        env.Sun.Direction = dir;
        // three's shadow camera 1:1 (ShadowFilter.Three): an orthographic box at the light looking at its target, no
        // texel snapping. The PCF taps, shadow.bias / normalBias / radius / intensity run in the three programs.
        var sc = d.shadow.camera;
        double zoom = Math.Max(sc.zoom, 1e-6);
        double hx = (sc.right - sc.left) / (2 * zoom), hy = (sc.top - sc.bottom) / (2 * zoom);
        double cx = (sc.right + sc.left) / 2, cy = (sc.top + sc.bottom) / 2;
        // the view basis three's camera.lookAt builds (up = +Y): x = up × z, y = z × x, z = light − target
        var z = -dir;
        var up = Math.Abs(NVector3.Dot(z, NVector3.UnitY)) > 0.99f ? NVector3.UnitZ : NVector3.UnitY;
        var xAxis = NVector3.Normalize(NVector3.Cross(up, z));
        var yAxis = NVector3.Cross(z, xAxis);
        sh.Filter = ShadowFilter.Three;
        sh.SnapToTexels = false;
        sh.Focus = tgt + xAxis * (float)cx + yAxis * (float)cy;
        sh.LightDistance = travel.Length();
        sh.Near = (float)sc.near;
        sh.Far = (float)sc.far;
        sh.Distance = (float)hx;
        sh.DistanceY = (float)hy;
        sh.Resolution = (int)Math.Clamp(Math.Max(d.shadow.mapSize.x, d.shadow.mapSize.y), 16, 8192);
        sh.Strength = (float)d.shadow.intensity;
        sh.Bias = (float)d.shadow.bias;
        sh.NormalBias = (float)d.shadow.normalBias;
        sh.SoftnessTexels = (float)d.shadow.radius;
    }

    private void ConfigureOutput(WorldEnvironment env, Scene? scene, bool toScreen, PostSettings? post)
    {
        var fx = env.PostFx;
        Color bg = scene?.background as Color ?? _clearColor;
        if (toScreen)
        {
            // three without a composer = the engine's PostFx.InShader: no HDR target, every material tone-maps and
            // encodes itself (the three programs do it from renderer.toneMapping; engine-native content in the same
            // world follows the same settings), and the clear colour is encoded like scene.background.
            fx.Enabled = true;
            fx.InShader = true;
            fx.Passes.Clear();
            fx.Exposure = toneMapping != THREE.NoToneMapping ? (float)toneMappingExposure : 1f;
            fx.Tonemap = EngineTonemap(toneMapping);
            fx.SrgbOutput = outputColorSpace == THREE.SRGBColorSpace;
            fx.Gamma = 1f;
            env.Sky = new NVector3((float)bg.r, (float)bg.g, (float)bg.b);
        }
        else
        {
            // Composer: linear HDR target → engine post stack (bloom) → OutputPass (tone mapping + sRGB) in the resolve.
            fx.Enabled = true;
            fx.InShader = false;
            fx.Passes.Clear();
            if (post != null)
                fx.Passes.AddRange(post.Passes);
            env.Sky = new NVector3((float)bg.r, (float)bg.g, (float)bg.b);
            bool output = post?.Output ?? true;
            fx.Exposure = output && toneMapping != THREE.NoToneMapping ? (float)toneMappingExposure : 1f;
            fx.Tonemap = !output ? TonemapMode.None : EngineTonemap(toneMapping);
            fx.SrgbOutput = output && outputColorSpace == THREE.SRGBColorSpace;
            fx.Gamma = 1f;
            fx.Contrast = 1;
            fx.Saturation = 1;
            fx.Vignette = 0;
            fx.Tint = NVector3.One;
            fx.PixelArt.Enabled = false;
            fx.Battlemap.Enabled = false;
            var b = fx.Bloom;
            b.Enabled = post?.Bloom == true;
            b.Mode = BloomMode.Unreal;
            if (post != null)
            {
                b.Intensity = (float)post.BloomStrength;
                b.Radius = (float)post.BloomRadius;
                b.Threshold = (float)post.BloomThreshold;
            }
        }
    }

    private static TonemapMode EngineTonemap(int toneMapping) => toneMapping switch
    {
        THREE.ACESFilmicToneMapping => TonemapMode.AcesFilmic,
        THREE.NeutralToneMapping => TonemapMode.Neutral,
        THREE.ReinhardToneMapping => TonemapMode.Reinhard,
        THREE.AgXToneMapping => TonemapMode.AgX,
        THREE.CineonToneMapping => TonemapMode.Cineon,
        _ => TonemapMode.None,   // NoToneMapping / LinearToneMapping (exposure + clamp)
    };

    // ── camera ──

    private NVector3 _engineTarget;
    private void SyncCamera(BdvEngine.Camera ec, Camera camera)
    {
        var m = camera.matrixWorld.ToNumerics();
        var pos = m.Translation;
        var fwd = -NVector3.Normalize(new NVector3(m.M31, m.M32, m.M33));
        var up = NVector3.Normalize(new NVector3(m.M21, m.M22, m.M23));
        float focusDist = 10f;
        ec.Position = pos;
        ec.Target = pos + fwd * focusDist;
        ec.Up = up;
        _engineTarget = ec.Target;
        if (camera is PerspectiveCamera pc)
        {
            ec.Mode = ProjectionMode.Perspective;
            ec.FieldOfView = (float)(2 * Math.Atan(Math.Tan(MathUtils.DEG2RAD * 0.5 * pc.fov) / pc.zoom));
            ec.Near = (float)pc.near;
            ec.Far = (float)pc.far;
        }
        else if (camera is OrthographicCamera oc)
        {
            double dx = (oc.right - oc.left) / (2 * oc.zoom), dy = (oc.top - oc.bottom) / (2 * oc.zoom), cx = (oc.right + oc.left) / 2, cy = (oc.top + oc.bottom) / 2;
            ec.Mode = ProjectionMode.OrthographicView;
            ec.OrthoLeft = (float)(cx - dx);
            ec.OrthoRight = (float)(cx + dx);
            ec.OrthoBottom = (float)(cy - dy);
            ec.OrthoTop = (float)(cy + dy);
            ec.Near = (float)oc.near;
            ec.Far = (float)oc.far;
        }
    }

    // ── graph ──

    /// <summary>Sync the children of <paramref name="o"/>; true when something in them is drawn by this render.</summary>
    private bool SyncChildrenOf(Object3D o, SimObject sim, World? w, bool isRoot = false)
    {
        var nb = BridgeOrNull(o)!;
        if (nb.ChildrenVersion != o._structVersion)
        {
            nb.ChildrenVersion = o._structVersion;
            // detach sims of children that left; attach new ones (order is irrelevant for rendering)
            for (int i = sim.Children.Count - 1; i >= 0; i--)
            {
                var cs = sim.Children[i];
                if (cs.Name == NodeBridge.BackgroundName)
                    continue;
                bool keep = false;
                foreach (var c in o.children)
                if (BridgeOrNull(c) is { } cb && ReferenceEquals(cb.Sim, cs))
                {
                    keep = true;
                    break;
                }
                if (!keep)
                    sim.RemoveChild(cs);
            }
        }
        bool any = false;
        for (int i = 0; i < o.children.Count; i++)
            any |= SyncNode(o.children[i], sim, w);
        return any;
    }

    /// <summary>Sync <paramref name="o"/> and its subtree; true when something in it is drawn by this render. A subtree that
    /// draws nothing here (another layer — a view-model or FX pass of the same scene —, or no shadow casters in a shadow
    /// map) is hidden as a whole (<c>sim.Visible</c> false: no matrix rebake, no collection) and keeps its components
    /// attached, instead of detaching them in one render and attaching them again in the next.</summary>
    private bool SyncNode(Object3D o, SimObject parentSim, World? w)
    {
        var nb = Bridge(o, w);
        var sim = nb.Sim;
        if (!ReferenceEquals(sim.Parent, parentSim))
        {
            sim.Parent?.RemoveChild(sim);
            parentSim.AddChild(sim);
        }
        sim.Visible = o.visible;
        if (!o.visible)
            return false;
        var shadowPass = ThreeFrame.Current.ShadowPass;
        // (three updates LODs in projectObject with the view camera, before the shadow pass: a shadow map sees those levels)
        if (o is LOD lod && lod.autoUpdate && (shadowPass?.ViewCamera ?? _camera) is { } lodCam)
            lod.update(lodCam);

        SyncTransform(o, nb);

        var layerCam = shadowPass?.ViewCamera ?? _camera;
        bool drawn = layerCam == null || o.layers.test(layerCam.layers);
        bool geometry = o.GeometryOrNull != null;
        // draws something in this render: in a shadow map only casters do
        bool draws = geometry && drawn && (shadowPass == null || o.castShadow);
        if (draws)
        {
            nb.SyncDrawable(this, true, w);
            // three draws with the matrixWorld the object has after its onBeforeRender (a sky placed at the camera there)
            if (o.onBeforeRender != null)
                SyncTransform(o, nb);
        }

        bool any = SyncChildrenOf(o, sim, w);
        if (draws)
            return true;
        if (!any)
        {
            sim.Visible = false;
            return false;
        }
        // nothing of its own here, but descendants draw: its own components stay out of this render
        if (geometry)
            nb.SyncDrawable(this, drawn, w);
        return true;
    }

    /// <summary>The engine transform of <paramref name="o"/> (exact TRS; decomposed when the matrix is hand-set or pivoted —
    /// only when that matrix changed since the last sync of this bridge: static scenery has matrixAutoUpdate off).</summary>
    private static void SyncTransform(Object3D o, NodeBridge nb)
    {
        var t = nb.Sim.Transform;
        t.UseOrientation = true;
        if (o.matrixAutoUpdate && o.pivot == null)
        {
            t.Position = o.position.ToNumerics();
            t.Orientation = o.quaternion.ToNumerics();
            t.Scale = o.scale.ToNumerics();
            nb.DecomposedMatrix = null;
        }
        else
        {
            var e = o.matrix.elements;
            var last = nb.DecomposedMatrix;
            if (last != null && e.AsSpan().SequenceEqual(last))
                return;
            o.matrix.decompose(_dp, _dq, _ds);
            t.Position = _dp.ToNumerics();
            t.Orientation = _dq.ToNumerics();
            t.Scale = _ds.ToNumerics();
            last ??= nb.DecomposedMatrix = new double[16];
            e.AsSpan().CopyTo(last);
        }
    }

    // ── renderBufferDirect ──

    /// <summary>
    /// three's <c>renderer.renderBufferDirect(camera, scene, geometry, material, object, group)</c>: draw
    /// <paramref name="object"/> with <paramref name="geometry"/> and <paramref name="material"/> (no scene override) in the
    /// current render. Called from that object's <c>onBeforeRender</c> (the usual case: a substitute draw in an override pass
    /// such as GTAO's normal pass) it joins the render being drawn, at the object's place, with its transform and the
    /// render's lights. Called elsewhere it draws right away into the current target or canvas (no clear, no background,
    /// no lights: unlit / shader materials) — after the current render when it comes from another object's callback.
    /// </summary>
    public void renderBufferDirect(Camera camera, Object3D? scene, BufferGeometry geometry, Material material, Object3D @object, GeometryGroup? group)
    {
        if (geometry == null || material == null || @object == null)
            return;
        var nb = NodeBridge.DirectTarget;
        if (nb != null && ReferenceEquals(nb.Object, @object))
        {
            nb.AddDirect(this, geometry, material, group);
            return;
        }
        if (_rendering > 0)
        {
            _deferredDirect.Add((camera, geometry, material, @object, group));
            return;
        }
        DrawDirect(camera, geometry, material, @object, group);
    }
    private int _rendering;
    private readonly List<(Camera camera, BufferGeometry geometry, Material material, Object3D obj, GeometryGroup? group)> _deferredDirect = new();
    private Mesh? _directMesh;

    private void DrawDirect(Camera camera, BufferGeometry geometry, Material material, Object3D obj, GeometryGroup? group)
    {
        _directMesh ??= new Mesh(geometry, material) { name = "renderBufferDirect", matrixAutoUpdate = false, matrixWorldAutoUpdate = false, frustumCulled = false };
        _directMesh.geometry = geometry;
        _directMesh.material = material;
        obj.updateWorldMatrix(true, false);
        _directMesh.matrix.copy(obj.matrixWorld);
        _directMesh.matrixWorld.copy(obj.matrixWorld);
        _directMesh.renderOrder = obj.renderOrder;
        _directMesh.layers.mask = camera.layers.mask;
        bool ac = autoClear;
        autoClear = false;
        try
        {
            render(_directMesh, camera);
        }
        finally { autoClear = ac; }
    }

    private void FlushDeferredDirect()
    {
        if (_deferredDirect.Count == 0 || _rendering > 0)
            return;
        var items = _deferredDirect.ToArray();
        _deferredDirect.Clear();
        foreach (var (camera, geometry, material, obj, group) in items)
            DrawDirect(camera, geometry, material, obj, group);
    }
    private static readonly Vector3 _dp = new(), _ds = new();
    private static readonly Quaternion _dq = new();

    internal int Frame => _frame;
    internal Scene? CurrentScene => _scene;
    internal Camera? CurrentCamera => _camera;

    // ── background texture ──

    private ShaderMaterial? _bgMaterial;
    private Mesh? _bgMesh;
    private void SyncBackground(Scene? scene, World? w, SimObject root)
    {
        if (scene?.background is Texture tex)
        {
            if (_bgMesh == null)
            {
                var lib = ShaderChunkSource.Lib["background"];
                _bgMaterial = new ShaderMaterial
                {
                    name = "BackgroundMaterial",
                    vertexShader = lib.Vertex,
                    fragmentShader = lib.Fragment,
                    uniforms = new { t2D = new { value = (Texture?)null }, uvTransform = new { value = new Matrix3() }, backgroundIntensity = new { value = 1.0 } },
                    depthTest = true,
                    depthWrite = false,
                    fog = false,
                };
                var g = new BufferGeometry();
                g.setAttribute("position", new Float32BufferAttribute(new double[] { -1, -1, 0, 1, -1, 0, 1, 1, 0, -1, 1, 0 }, 3));
                g.setAttribute("uv", new Float32BufferAttribute(new double[] { 0, 0, 1, 0, 1, 1, 0, 1 }, 2));
                g.setIndex(new[] { 0, 1, 2, 0, 2, 3 });
                _bgMesh = new Mesh(g, _bgMaterial) { name = NodeBridge.BackgroundName, frustumCulled = false };
            }
            var u = _bgMaterial!.UniformsObject;
            u["t2D"].value = tex;
            if (tex.matrixAutoUpdate)
                tex.updateMatrix();
            ((Matrix3)u["uvTransform"].value!).copy(tex.matrix);
            u["backgroundIntensity"].value = scene.backgroundIntensity;
            _bgMaterial.toneMapped = ColorManagement.getTransfer(tex.colorSpace) != THREE.SRGBTransfer;
            var nb = Bridge(_bgMesh, w);
            if (!ReferenceEquals(nb.Sim.Parent, root))
            {
                nb.Sim.Parent?.RemoveChild(nb.Sim);
                root.AddChild(nb.Sim);
            }
            nb.Sim.Visible = true;
            nb.SyncDrawable(this, true, w);
        }
        else if (_bgMesh?._bridge != null)
            _bgMesh._bridge.Sim.Visible = false;
    }
}

/// <summary>Engine mirror of one Object3D: its SimObject and the components that draw it.</summary>
internal sealed class NodeBridge
{
    public const string BackgroundName = "__three_background";
    public readonly Object3D Object;
    public readonly SimObject Sim;
    public int ChildrenVersion = -1;
    /// <summary>The (hand-set) matrix last decomposed into the engine transform (WebGLRenderer.SyncTransform).</summary>
    public double[]? DecomposedMatrix;
    private readonly List<(EMesh mesh, EMaterial mat)> _pairs = new();
    private readonly List<(EMesh mesh, EMaterial mat)> _scratch = new();
    private readonly List<IComponent> _components = new();
    private readonly Dictionary<(EMesh, EMaterial), IComponent> _compCache = new();
    private bool _hidden;
    // instancing

    // skinning
    private Skin? _skin;
    private Skeleton? _skinSkeleton;
    private long _skinStamp;

    /// <summary>A bridge of the shadow tree (shadow-map renders).</summary>
    public readonly bool Shadow;
    public NodeBridge(Object3D o, SimObject sim, bool shadow = false)
    {
        Object = o;
        Sim = sim;
        Shadow = shadow;
    }

    public void SyncDrawable(WebGLRenderer r, bool drawn, World? w)
    {
        var o = Object;
        if (!drawn)
        {
            SetHidden(true);
            return;
        }
        SetHidden(false);
        var tf = ThreeFrame.Current;
        int frame = r.Frame;
        var scene = r.CurrentScene;
        _scratch.Clear();

        // three's renderObject order per render item: object.onBeforeRender (it may change the draw range — a negative
        // count draws nothing — or draw something else in its place with renderer.renderBufferDirect), material.onBeforeRender,
        // the draw (from the draw range as it is now), object.onAfterRender
        _hooksState = tf.ShadowPass != null ? 2 : 0;
        if (tf.ShadowPass is { } shadowPass)
            ShadowItems(r, shadowPass, frame, tf);   // a shadow map: casters with their depth materials
        else
            switch (o)
            {
                case BatchedMesh bm:
                    {
                        // one instanced draw per geometry in use (three: one multi-draw)
                        var m = Override(scene, bm.material);
                        if (m == null || !m.visible)
                            break;
                        BeforeItem(r, scene, bm, bm.GeometryOrNull, m, null);
                        foreach (var grp in bm.DrawGroups())
                        {
                            var gg = grp.Geometry;
                            var ggb = GeometryBridge.For(gg);
                            AddPair(r, bm, m, DrawKind.Batched, ggb.Info(frame).WithBatchingColor(bm.HasColors), ggb, false, 0, -1, 0, -1, frame, tf);
                        }
                        AfterItem(r, scene, bm, bm.GeometryOrNull, m, null);
                        break;
                    }
                case Mesh mesh:
                    {
                        var g = mesh.geometry;
                        var gb = GeometryBridge.For(g);
                        var gi = gb.Info(frame);   // [perf] cached per render
                        bool skinned = mesh is SkinnedMesh sm && sm.skeleton != null && g.getAttribute("skinIndex") != null;
                        var dr = g.drawRange;
                        if (mesh.materials != null && g.groups.Count > 0)
                        {
                            foreach (var grp in g.groups)
                            {
                                if (grp.materialIndex < 0 || grp.materialIndex >= mesh.materials.Length)
                                    continue;
                                var gm = Override(scene, mesh.materials[grp.materialIndex]);
                                if (gm == null || !gm.visible)
                                    continue;
                                BeforeItem(r, scene, mesh, g, gm, grp);
                                int start = Math.Max(grp.start, dr.start);
                                double end = Math.Min(grp.start + grp.count, dr.start + dr.count);
                                // one engine mesh per group (its index range), the draw range applied with Mesh.SetDrawRange
                                if (end > start)
                                    AddPair(r, mesh, gm, DrawKind.Mesh, gi, gb, skinned, grp.start, double.IsInfinity(grp.count) ? -1 : (int)grp.count,
                                            start - grp.start, double.IsInfinity(end) ? -1 : (int)(end - start), frame, tf);
                                else
                                    MaterialHook(r, mesh, gm);
                                AfterItem(r, scene, mesh, g, gm, grp);
                            }
                        }
                        else
                        {
                            var m = Override(scene, mesh.material);
                            if (m != null && m.visible)
                            {
                                BeforeItem(r, scene, mesh, g, m, null);
                                if (dr.count >= 0)
                                {
                                    int count = double.IsInfinity(dr.count) ? -1 : (int)dr.count;
                                    AddPair(r, mesh, m, DrawKind.Mesh, gi, gb, skinned, 0, -1, dr.start, count, frame, tf);
                                }
                                else
                                    MaterialHook(r, mesh, m);   // three: drawCount < 0 → nothing drawn
                                AfterItem(r, scene, mesh, g, m, null);
                            }
                        }
                        break;
                    }
                case Points pts:
                    {
                        var m = Override(scene, pts.material);
                        if (m != null && m.visible)
                        {
                            var g = pts.geometry;
                            var dr = g.drawRange;
                            BeforeItem(r, scene, pts, g, m, null);
                            if (dr.count >= 0)
                                AddPair(r, pts, m, DrawKind.Points, GeometryInfo.Of(g), GeometryBridge.For(g), false, 0, -1, dr.start, double.IsInfinity(dr.count) ? -1 : (int)dr.count, frame, tf);
                            else
                                MaterialHook(r, pts, m);
                            AfterItem(r, scene, pts, g, m, null);
                        }
                        break;
                    }
                case Line line:
                    {
                        var m = Override(scene, line.material);
                        if (m != null && m.visible)
                        {
                            var g = line.geometry;
                            var dr = g.drawRange;
                            BeforeItem(r, scene, line, g, m, null);
                            if (dr.count >= 0)
                                AddPair(r, line, m, DrawKind.Line, GeometryInfo.Of(g), GeometryBridge.For(g), false, 0, -1, dr.start, double.IsInfinity(dr.count) ? -1 : (int)dr.count, frame, tf);
                            else
                                MaterialHook(r, line, m);
                            AfterItem(r, scene, line, g, m, null);
                        }
                        break;
                    }
                case Sprite sp:
                    {
                        var m = sp.material;
                        if (m.visible)
                        {
                            BeforeItem(r, scene, sp, sp.geometry, m, null);
                            AddPair(r, sp, m, DrawKind.Sprite, GeometryInfo.Of(sp.geometry), GeometryBridge.For(sp.geometry), false, 0, -1, 0, -1, frame, tf);
                            AfterItem(r, scene, sp, sp.geometry, m, null);
                        }
                        break;
                    }
            }

        // components follow the (mesh, material) list
        bool same = _scratch.Count == _pairs.Count;
        for (int i = 0; same && i < _pairs.Count; i++)
            same = ReferenceEquals(_pairs[i].mesh, _scratch[i].mesh) && ReferenceEquals(_pairs[i].mat, _scratch[i].mat);
        if (!same)
        {
            // cached components are detached, not unloaded: unloading deleted their instance buffers, and a recreated buffer
            // that got the same GL name was taken for the one still bound in the mesh's VAO (stale instances on screen)
            foreach (var c in _components)
            {
                if (c is SkinnedMeshComponent)
                    Sim.RemoveComponent(c);
                else
                    Sim.DetachComponent(c);
            }
            _components.Clear();
            _pairs.Clear();
            _pairs.AddRange(_scratch);
            foreach (var (em, mat) in _pairs)
            {
                IComponent comp;
                if (o is SkinnedMesh skm && em.IsSkinned)
                {
                    MaterialManager.Register(mat);
                    comp = new SkinnedMeshComponent(em, mat.Name, EnsureSkin(skm, w)) { SortId = o.id, Tag = o };
                }
                else if (!_compCache.TryGetValue((em, mat), out comp!))
                {
                    // a material switched back and forth (a full-screen quad drawing pass after pass) reuses its components:
                    // no allocation per switch
                    comp = o is InstancedMesh or BatchedMesh ? new InstancedMeshComponent(em, mat, 0) { SortId = o.id, Tag = o } : new MeshComponent(em, mat) { SortId = o.id, Tag = o };
                    if (_compCache.Count >= 16)
                    {
                        foreach (var old in _compCache.Values)
                        if (!_components.Contains(old))
                            old.Unload();   // dropped: free their GPU data
                        _compCache.Clear();
                    }
                    _compCache[(em, mat)] = comp;
                }
                Sim.AddComponent(comp);
                _components.Add(comp);
            }
        }

        // per-frame data of special components
        if (o is InstancedMesh inst)
        {
            foreach (var c in _components)
            {
                if (c is not InstancedMeshComponent imc)
                    continue;
                var ma = inst.instanceMatrix.FloatArray!;
                // versions are tracked per component: a bridge alternating between component sets (the same object drawn
                // with two program variants in one frame, e.g. into a target and to the screen) updates each of them
                if (!ReferenceEquals(imc.MatrixData, ma))
                    imc.SetMatrixData(ma);
                if (imc.SyncVersion != inst.instanceMatrix.version)
                {
                    imc.MarkMatricesDirty();
                    imc.SyncVersion = inst.instanceMatrix.version;
                }
                imc.Count = Math.Min(inst.count, imc.Capacity);
                // three sorts an InstancedMesh by its boundingSphere centre (computed lazily on first render, then kept)
                imc.SortCentre = inst.ObjectBoundingSphere?.center.ToNumerics();
                var ic = inst.instanceColor?.FloatArray;
                if (!ReferenceEquals(imc.ColorData, ic))
                    imc.SetColorData(ic, 3);
                if (inst.instanceColor != null && imc.SyncColorVersion != inst.instanceColor.version)
                {
                    imc.MarkColorsDirty();
                    imc.SyncColorVersion = inst.instanceColor.version;
                }
                imc.FrustumCulled = inst.frustumCulled;
            }
        }
        if (o is BatchedMesh bmesh)
        {
            var groups = bmesh.DrawGroups();
            for (int i = 0; i < _components.Count && i < groups.Count; i++)
            {
                if (_components[i] is not InstancedMeshComponent imc)
                    continue;
                var grp = groups[i];
                if (!ReferenceEquals(imc.MatrixData, grp.Matrices))
                    imc.SetMatrixData(grp.Matrices);
                if (!ReferenceEquals(imc.ColorData, grp.Colors))
                    imc.SetColorData(grp.Colors, 4);
                var ids = imc.FindInstanceAttribute("engineBatchIdIn");
                if (ids == null || !ReferenceEquals(ids.Data, grp.Ids))
                    ids = imc.SetInstanceAttribute("engineBatchIdIn", 1, grp.Ids);
                // per component (see the InstancedMesh case): every component set of this object sees each group change
                if (imc.SyncVersion != grp.Version || !ReferenceEquals(imc.SyncSource, grp))
                {
                    imc.MarkMatricesDirty();
                    if (grp.Colors != null)
                        imc.MarkColorsDirty();
                    ids.MarkDirty();
                    imc.SyncVersion = grp.Version;
                    imc.SyncSource = grp;
                }
                imc.Count = Math.Min(grp.Count, imc.Capacity);
                imc.FrustumCulled = bmesh.frustumCulled;
            }
        }
        if (o is SkinnedMesh sk2 && _skin != null && SkinStamp(sk2) != _skinStamp)
        {
            var skin = EnsureSkin(sk2, w);
            foreach (var c in _components)
            if (c is SkinnedMeshComponent smc && !ReferenceEquals(smc.Skin, skin) && smc.Skin.JointCount == skin.JointCount)
                smc.SetSkin(skin);
        }

    }

    /// <summary>three's WebGLShadowMap.renderObject for this object: a shadow caster's items drawn with their depth materials
    /// (no scene.overrideMaterial, no onBeforeRender / material.onBeforeRender: object.onBeforeShadow / onAfterShadow instead).
    /// Meshes (incl. instanced / skinned / batched), lines and points cast; sprites do not.</summary>
    private void ShadowItems(WebGLRenderer r, ShadowPassInfo sp, int frame, ThreeFrame tf)
    {
        var o = Object;
        if (!o.castShadow)
            return;
        switch (o)
        {
            case BatchedMesh bm:
                {
                    var m = bm.material;
                    if (m == null || !m.visible)
                        break;
                    var dm = r.ShadowDepthMaterial(bm, m, sp);
                    o.onBeforeShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, bm.GeometryOrNull, dm, null);
                    foreach (var grp in bm.DrawGroups())
                    {
                        var gg = grp.Geometry;
                        var ggb = GeometryBridge.For(gg);
                        AddPair(r, bm, dm, DrawKind.Batched, ggb.Info(frame).WithBatchingColor(bm.HasColors), ggb, false, 0, -1, 0, -1, frame, tf, materialHook: false);
                    }
                    o.onAfterShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, bm.GeometryOrNull, dm, null);
                    break;
                }
            case Mesh mesh:
                {
                    var g = mesh.geometry;
                    var gb = GeometryBridge.For(g);
                    var gi = gb.Info(frame);
                    bool skinned = mesh is SkinnedMesh sm && sm.skeleton != null && g.getAttribute("skinIndex") != null;
                    if (mesh.materials != null)
                    {
                        foreach (var grp in g.groups)
                        {
                            if (grp.materialIndex < 0 || grp.materialIndex >= mesh.materials.Length)
                                continue;
                            var gm = mesh.materials[grp.materialIndex];
                            if (gm == null || !gm.visible)
                                continue;
                            var dm = r.ShadowDepthMaterial(mesh, gm, sp);
                            o.onBeforeShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, g, dm, grp);
                            var dr = g.drawRange;
                            int start = Math.Max(grp.start, dr.start);
                            double end = Math.Min(grp.start + grp.count, dr.start + dr.count);
                            if (end > start)
                                AddPair(r, mesh, dm, DrawKind.Mesh, gi, gb, skinned, grp.start, double.IsInfinity(grp.count) ? -1 : (int)grp.count,
                                        start - grp.start, double.IsInfinity(end) ? -1 : (int)(end - start), frame, tf, materialHook: false);
                            o.onAfterShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, g, dm, grp);
                        }
                    }
                    else if (mesh.material is { visible: true } m)
                    {
                        var dm = r.ShadowDepthMaterial(mesh, m, sp);
                        o.onBeforeShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, g, dm, null);
                        var dr = g.drawRange;   // (read after onBeforeShadow, which may change it)
                        if (dr.count >= 0)
                            AddPair(r, mesh, dm, DrawKind.Mesh, gi, gb, skinned, 0, -1, dr.start, double.IsInfinity(dr.count) ? -1 : (int)dr.count, frame, tf, materialHook: false);
                        o.onAfterShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, g, dm, null);
                    }
                    break;
                }
            case Points pts when pts.material is { visible: true } pm:
                {
                    var dm = r.ShadowDepthMaterial(pts, pm, sp);
                    var g = pts.geometry;
                    o.onBeforeShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, g, dm, null);
                    var dr = g.drawRange;
                    if (dr.count >= 0)
                        AddPair(r, pts, dm, DrawKind.Points, GeometryInfo.Of(g), GeometryBridge.For(g), false, 0, -1, dr.start, double.IsInfinity(dr.count) ? -1 : (int)dr.count, frame, tf, materialHook: false);
                    o.onAfterShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, g, dm, null);
                    break;
                }
            case Line line when line.material is { visible: true } lm:
                {
                    var dm = r.ShadowDepthMaterial(line, lm, sp);
                    var g = line.geometry;
                    o.onBeforeShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, g, dm, null);
                    var dr = g.drawRange;
                    if (dr.count >= 0)
                        AddPair(r, line, dm, DrawKind.Line, GeometryInfo.Of(g), GeometryBridge.For(g), false, 0, -1, dr.start, double.IsInfinity(dr.count) ? -1 : (int)dr.count, frame, tf, materialHook: false);
                    o.onAfterShadow?.Invoke(r, o, sp.ViewCamera, sp.ShadowCamera, g, dm, null);
                    break;
                }
        }
    }

    private static Material? Override(Scene? scene, Material? m) => scene?.overrideMaterial != null && (m?.allowOverride ?? true) ? scene.overrideMaterial : m;

    /// <summary>The bridge whose object's <c>onBeforeRender</c> is running: <see cref="WebGLRenderer.renderBufferDirect"/>
    /// for that object adds its draw to this render (at the object's place, with its transform).</summary>
    [ThreadStatic] internal static NodeBridge? DirectTarget;
    private (int frame, ThreeFrame tf) _itemCtx;

    /// <summary>Whether three would put this object in its render list (frustumCulled objects outside the render camera's
    /// frustum are not): only then does it call the item hooks. Sprites test their quad, other objects their bounding sphere.
    /// Cached per sync of this object.</summary>
    private bool InThreeFrustum()
    {
        var o = Object;
        if (!o.frustumCulled)
            return true;
        var f = ThreeFrame.Current.ViewFrustum;
        return o is Sprite sp ? f.intersectsSprite(sp) : f.intersectsObject(o);
    }
    /// <summary>0: not tested yet this sync, 1: hooks run, 2: culled by three's frustum (no hooks).</summary>
    private int _hooksState;
    private bool _hooksOn
    {
        get
        {
            if (_hooksState == 0)
                _hooksState = InThreeFrustum() ? 1 : 2;
            return _hooksState == 1;
        }
    }

    /// <summary>three's <c>object.onBeforeRender(renderer, scene, camera, geometry, material, group)</c> of one render item.</summary>
    private void BeforeItem(WebGLRenderer r, Scene? scene, Object3D o, BufferGeometry? g, Material m, GeometryGroup? grp)
    {
        if (o.onBeforeRender == null || scene == null || r.CurrentCamera == null || r.SuppressHooks || !_hooksOn)
            return;
        var prev = DirectTarget;
        DirectTarget = this;
        _itemCtx = (r.Frame, ThreeFrame.Current);
        try
        {
            o.onBeforeRender(r, scene, r.CurrentCamera, g, m, grp);
        }
        finally { DirectTarget = prev; }
    }

    /// <summary>three's <c>object.onAfterRender(…)</c> right after the item's draw.</summary>
    private void AfterItem(WebGLRenderer r, Scene? scene, Object3D o, BufferGeometry? g, Material m, GeometryGroup? grp)
    {
        if (o.onAfterRender == null || scene == null || r.CurrentCamera == null || r.SuppressHooks || !_hooksOn)
            return;
        o.onAfterRender(r, scene, r.CurrentCamera, g, m, grp);
    }

    /// <summary>three's <c>material.onBeforeRender</c> of an item that draws nothing (renderObject still calls it).</summary>
    private void MaterialHook(WebGLRenderer r, Object3D o, Material m)
    {
        if (!r.SuppressHooks && _hooksOn)
            m.onBeforeRender?.Invoke(r, r.CurrentScene, r.CurrentCamera, o.GeometryOrNull, o, null);
    }

    /// <summary><see cref="WebGLRenderer.renderBufferDirect"/> from this object's <c>onBeforeRender</c>: <paramref name="g"/>
    /// drawn with <paramref name="m"/> (no override) as one more draw of this object in the render being synced.</summary>
    internal void AddDirect(WebGLRenderer r, BufferGeometry g, Material m, GeometryGroup? grp)
    {
        var o = Object;
        var (frame, tf) = _itemCtx;
        var gb = GeometryBridge.For(g);
        var dr = g.drawRange;
        switch (o)
        {
            case Points:
                if (dr.count >= 0)
                    AddPair(r, o, m, DrawKind.Points, GeometryInfo.Of(g), gb, false, 0, -1, dr.start, double.IsInfinity(dr.count) ? -1 : (int)dr.count, frame, tf, materialHook: false);
                break;
            case Line:
                if (dr.count >= 0)
                    AddPair(r, o, m, DrawKind.Line, GeometryInfo.Of(g), gb, false, 0, -1, dr.start, double.IsInfinity(dr.count) ? -1 : (int)dr.count, frame, tf, materialHook: false);
                break;
            case Sprite:
                AddPair(r, o, m, DrawKind.Sprite, GeometryInfo.Of(g), gb, false, 0, -1, 0, -1, frame, tf, materialHook: false);
                break;
            default:
                {
                    var gi = gb.Info(frame);
                    bool skinned = o is SkinnedMesh sm && sm.skeleton != null && g.getAttribute("skinIndex") != null;
                    if (grp != null)
                    {
                        int start = Math.Max(grp.start, dr.start);
                        double end = Math.Min(grp.start + grp.count, dr.start + dr.count);
                        if (end > start)
                            AddPair(r, o, m, DrawKind.Mesh, gi, gb, skinned, grp.start, double.IsInfinity(grp.count) ? -1 : (int)grp.count,
                                    start - grp.start, double.IsInfinity(end) ? -1 : (int)(end - start), frame, tf, materialHook: false);
                    }
                    else if (dr.count >= 0)
                        AddPair(r, o, m, DrawKind.Mesh, gi, gb, skinned, 0, -1, dr.start, double.IsInfinity(dr.count) ? -1 : (int)dr.count, frame, tf, materialHook: false);
                    break;
                }
        }
    }

    /// <param name="groupStart">/<paramref name="groupCount"/>: the index range one engine mesh covers (a material group;
    /// 0, -1 = the whole geometry). <paramref name="rangeStart"/>/<paramref name="rangeCount"/>: geometry.drawRange within it.</param>
    private void AddPair(WebGLRenderer r, Object3D o, Material m, DrawKind kind, GeometryInfo gi, GeometryBridge gb, bool skinned,
                         int groupStart, int groupCount, int rangeStart, int rangeCount, int frame, ThreeFrame tf, bool materialHook = true)
    {
        // Transparent DoubleSide: the engine material's Side = Double draws three's two passes (back faces, then front)
        // inside one sorted entry, with the DOUBLE_SIDED program (gl_FrontFacing picks the normal, as three's FLIP_SIDED
        // back pass does).
        var mb = MaterialBridge.For(m);
        var set = mb.Program(kind, gi, tf);
        // [mrt] WebGL 2 (Chrome / ANGLE) rejects a draw whose program has no active output for an enabled draw buffer
        // ("Active draw buffers with missing fragment shader outputs", GL_INVALID_OPERATION): nothing of it is drawn — e.g. a
        // built-in material, or a ShaderMaterial without the extra outputs, rendered into a count > 1 target. Not with
        // colorWrite = false. Only for multiple render targets: single-attachment targets and the window draw as before.
        if (tf.DrawBufferMask > 1 && m.colorWrite && (tf.DrawBufferMask & ~set.ActiveOutputMask) != 0)
        {
            MissingOutputs(set, tf.DrawBufferMask);
            if (materialHook && !r.SuppressHooks && _hooksOn)
                m.onBeforeRender?.Invoke(r, r.CurrentScene, r.CurrentCamera, o.GeometryOrNull, o, null);
            return;
        }
        GeoPrim prim = kind switch
        {
            DrawKind.Points => GeoPrim.Points,
            DrawKind.Line => o is LineSegments ? GeoPrim.Lines : o is LineLoop ? GeoPrim.LineLoop : GeoPrim.LineStrip,
            _ => m.wireframe ? GeoPrim.Wireframe : GeoPrim.Triangles,
        };
        bool colors = gi.ColorItemSize > 0 && (m.vertexColors || m is ShaderMaterial);
        var em = gb.Get(prim, colors, skinned, groupStart, groupCount, o.frustumCulled && o is not (InstancedMesh or BatchedMesh), frame);
        // geometry.drawRange (three's rule: wireframe indices are 2 per triangle index)
        int factor = prim == GeoPrim.Wireframe ? 2 : 1;
        em.SetDrawRange(rangeStart * factor, rangeCount < 0 ? -1 : rangeCount * factor);
        Vector2? center = o is Sprite sp ? sp.center : null;
        var emat = mb.Engine(set, o.castShadow, o.receiveShadow, o.renderOrder, center);
        if (materialHook && !r.SuppressHooks && _hooksOn)
            m.onBeforeRender?.Invoke(r, r.CurrentScene, r.CurrentCamera, o.GeometryOrNull, o, null);
        _scratch.Add((em, emat));
    }

    private static readonly HashSet<(ProgramSet, int)> _missingOutputsWarned = new();
    private static void MissingOutputs(ProgramSet set, int drawMask)
    {
        if (_missingOutputsWarned.Add((set, drawMask)))
            System.Console.Error.WriteLine($"THREE.WebGLRenderer: {set.Name} not drawn: active draw buffers with missing fragment shader outputs " +
                                           $"(draw buffers 0x{drawMask:x}, outputs 0x{set.ActiveOutputMask:x}; WebGL 2 rejects the draw)");
    }

    private void SetHidden(bool hidden)
    {
        if (_hidden == hidden)
            return;
        _hidden = hidden;
        foreach (var c in _components)
        {
            if (!hidden)
                Sim.AddComponent(c);
            else if (c is SkinnedMeshComponent)
                Sim.RemoveComponent(c);
            else
                Sim.DetachComponent(c);   // kept for re-attaching: no unload (see SyncDrawable)
        }
    }

    private long SkinStamp(SkinnedMesh sm)
    {
        long s = sm.skeleton?.GetHashCode() ?? 0;
        foreach (var e in sm.bindMatrix.elements)
            s = s * 31 + e.GetHashCode();
        if (sm.skeleton != null)
        foreach (var bi in sm.skeleton.boneInverses)
            s = s * 17 + bi.elements[12].GetHashCode() + bi.elements[0].GetHashCode();
        return s;
    }

    /// <summary>Engine skin over the bones' SimObjects: palette = inverse(mesh world) · boneWorld · (boneInverse · bindMatrix).</summary>
    private Skin EnsureSkin(SkinnedMesh sm, World? w)
    {
        long stamp = SkinStamp(sm);
        if (_skin != null && ReferenceEquals(_skinSkeleton, sm.skeleton) && stamp == _skinStamp)
            return _skin;
        var sk = sm.skeleton!;
        int n = Math.Min(sk.bones.Count, BdvEngine.Skin.MaxJoints);
        if (sk.bones.Count > BdvEngine.Skin.MaxJoints)
            System.Console.WriteLine($"[three] SkinnedMesh '{sm.name}': {sk.bones.Count} bones, the engine skins {BdvEngine.Skin.MaxJoints}.");
        var joints = new SimObject[n];
        var ib = new Matrix4x4[n];
        var tmp = new Matrix4();
        for (int i = 0; i < n; i++)
        {
            var bone = sk.bones[i];
            // (the joints of the tree this bridge is in: a shadow-map render skins against the shadow tree's bones)
            NodeBridge bb;
            if (Shadow)
                bb = bone._shadowBridge ??= new NodeBridge(bone, new SimObject(WebGLRenderer.NextId(w), bone.name + "#shadow"), shadow: true);
            else
                bb = bone._bridge ??= new NodeBridge(bone, new SimObject(WebGLRenderer.NextId(w), bone.name));
            joints[i] = bb.Sim;
            ib[i] = tmp.multiplyMatrices(sk.boneInverses[i], sm.bindMatrix).ToNumerics();
        }
        _skin = new Skin(joints, ib);
        _skinSkeleton = sk;
        _skinStamp = stamp;
        return _skin;
    }
}


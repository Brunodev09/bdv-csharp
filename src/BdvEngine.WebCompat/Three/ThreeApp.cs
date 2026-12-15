namespace BdvEngine.Three;

/// <summary>
/// One-file three.js prototypes on BdvEngine. A normal <see cref="Sketch"/> underneath (so <c>--shot</c>,
/// <c>--frames</c>, <c>--size</c>, <c>--nostats</c> and the live runner work unchanged).
///
/// <code>
/// #:project ../src/BdvEngine/BdvEngine.csproj
/// #:project ../src/BdvEngine.Editor/BdvEngine.Editor.csproj
/// using BdvEngine.Three;
/// using static BdvEngine.Three.THREE;
/// using Math = BdvEngine.Three.JsMath;
///
/// ThreeApp.Run((scene, camera, renderer) =>
/// {
///     scene.add(new HemisphereLight(0xffffff, 0x444444, 1.5));
///     var cube = new Mesh(new BoxGeometry(1, 1, 1), new MeshStandardMaterial { color = 0xc95a30, roughness = 0.6 });
///     scene.add(cube);
/// }, animate: dt => { /* per frame */ });
/// </code>
///
/// The pre-made camera matches the reference harness (fov 50, near 0.1, far 500, at (4,3,6) looking at (0,0.5,0));
/// <paramref name="init"/>'s scene/camera are rendered every frame. For the classic three.js structure (your own
/// <c>new WebGLRenderer()</c>, <c>renderer.setAnimationLoop(...)</c> or <c>requestAnimationFrame(animate)</c>), use the
/// <see cref="Run(System.Action{ThreeApp}, string, int, int)"/> overload: whatever <c>renderer.render(scene, camera)</c>
/// was last called with is what the engine shows.
/// </summary>
public sealed class ThreeApp
{
    public static ThreeApp? Instance
    {
        get; private set;
    }
    public World World
    {
        get;
    }
    public Scene scene
    {
        get;
    }
    public PerspectiveCamera camera
    {
        get;
    }
    public WebGLRenderer renderer
    {
        get;
    }
    /// <summary>Command-line style parameters (<c>--key value</c> pairs after <c>--</c>), like the harness's <c>params</c>.</summary>
    public IReadOnlyDictionary<string, string> @params
    {
        get;
    }
    /// <summary>Seconds since start (engine clock; deterministic under BDV_FIXED_DT).</summary>
    public double time => BdvEngine.Time.Total;

    internal static int ConfiguredWidth = 1280, ConfiguredHeight = 720;
    private readonly List<Action<double>> _onFrame = new();
    private readonly List<Action> _onHud = new();
    private bool _autoRender = true;
    private static readonly List<(int id, Action<double> cb)> _rafQueue = new(), _rafRun = new();
    private static int _rafId;
    private static readonly List<Delegate> _resize = new();

    private ThreeApp(World w, bool premade)
    {
        World = w;
        Instance = this;
        var args = Environment.GetCommandLineArgs();
        var prm = new Dictionary<string, string>();
        for (int i = 0; i < args.Length; i++)
            if (args[i].StartsWith("--") && args[i].Length > 2)
                prm[args[i][2..]] = i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[i + 1] : "true";
        @params = prm;
        scene = new Scene();
        camera = new PerspectiveCamera(50, ConfiguredWidth / (double)ConfiguredHeight, 0.1, 500);
        camera.position.set(4, 3, 6);
        camera.lookAt(0, 0.5, 0);
        renderer = new WebGLRenderer(new { preserveDrawingBuffer = true }) { world = w, _implicitDefault = !premade };   // like the reference harness
        _autoRender = premade;
    }

    /// <summary>Per-frame callback (seconds since last frame, clamped to 0.1 like the harness). <paramref name="takesOverRendering"/>:
    /// you call <c>renderer.render</c> yourself.</summary>
    public void onFrame(Action<double> fn, bool takesOverRendering = false)
    {
        _onFrame.Add(fn);
        if (takesOverRendering)
            _autoRender = false;
    }

    /// <summary>Per-frame HUD drawing after the 3D frame (engine <c>Gui.Root.Render</c>, 2D overlays): window pixels,
    /// never tonemapped, always on top. The DOM layer draws here too.</summary>
    public void onHud(Action fn) => _onHud.Add(fn);

    /// <summary>Harness-style sketch: a ready scene, camera and renderer; <paramref name="animate"/> runs every frame.</summary>
    public static void Run(Action<Scene, PerspectiveCamera, WebGLRenderer> init, Action<double>? animate = null,
                           string title = "three", int width = 1280, int height = 720)
        => Start(app => { init(app.scene, app.camera, app.renderer); if (animate != null) app.onFrame(animate); }, premade: true, title, width, height);

    /// <summary>Full control: build your own scene/camera/renderer inside <paramref name="init"/> (three.js example structure).</summary>
    public static void Run(Action<ThreeApp> init, string title = "three", int width = 1280, int height = 720)
        => Start(init, premade: false, title, width, height);

    private static void Start(Action<ThreeApp> init, bool premade, string title, int width, int height)
    {
        var args = Environment.GetCommandLineArgs();
        int si = Array.IndexOf(args, "--size");
        if (si >= 0 && si + 1 < args.Length)
        {
            var p = args[si + 1].ToLowerInvariant().Split('x');
            if (p.Length == 2 && int.TryParse(p[0], out var w) && int.TryParse(p[1], out var h))
            {
                width = w;
                height = h;
            }
        }
        ConfiguredWidth = width;
        ConfiguredHeight = height;
        ThreeApp? app = null;
        Sketch.Run(
            setup: w =>
            {
                app = new ThreeApp(w, premade);
                init(app);
                if (app._autoRender)
                    app.renderer.render(app.scene, app.camera);
            },
            update: (w, dt) => app?.Frame(dt),
            hud: w => { if (app != null) foreach (var f in app._onHud.ToArray()) f(); },
            title: title, width: width, height: height);
    }

    /// <summary>[framework] A pre-made app on a game scene's world (<c>scene.UseThree()</c>): the scene drives
    /// <see cref="Frame"/> and <see cref="RunHud"/>, and <see cref="Release"/> ends it when the scene stops.</summary>
    internal static ThreeApp ForScene(World world)
    {
        if (Gfx.WindowWidth > 0)
        {
            ConfiguredWidth = Gfx.WindowWidth;
            ConfiguredHeight = Gfx.WindowHeight;
        }
        return new ThreeApp(world, premade: true);
    }

    /// <summary>[framework] The app's HUD callbacks (what a sketch's hud pass runs).</summary>
    internal void RunHud()
    {
        foreach (var draw in _onHud.ToArray())
            draw();
    }

    /// <summary>[framework] The scene that made this app stopped: its picture leaves the world, its animation loop
    /// and queued frames end, and it is no longer <see cref="Instance"/>.</summary>
    internal void Release()
    {
        renderer.setAnimationLoop((Action<double>?)null);
        renderer.DetachFromWorld();
        _onFrame.Clear();
        _onHud.Clear();
        _rafQueue.Clear();
        _resize.Clear();
        if (ReferenceEquals(Instance, this))
            Instance = null;
    }

    private int _lastW, _lastH;
    internal void Frame(double dt)
    {
        double clamped = Math.Min(dt, 0.1);
        if (Gfx.WindowWidth > 0 && (Gfx.WindowWidth != _lastW || Gfx.WindowHeight != _lastH))
        {
            bool first = _lastW == 0;
            _lastW = Gfx.WindowWidth;
            _lastH = Gfx.WindowHeight;
            if (_autoRender)
            {
                camera.aspect = _lastW / (double)_lastH;
                camera.updateProjectionMatrix();
            }
            if (!first)
            foreach (var d in _resize)
                d.DynamicInvoke(d.Method.GetParameters().Length == 0 ? Array.Empty<object>() : new object?[] { null });
        }
        OrbitControls.PollAll();   // controls react to input like three's DOM handlers, before user code
        double ms = BdvEngine.Time.Total * 1000.0;
        if (FrameDriver != null)
            FrameDriver(ms);   // [web] the page's event loop (BdvEngine.Web.WebApp)
        else
        {
            // requestAnimationFrame callbacks queued during the previous frame
            _rafRun.Clear();
            _rafRun.AddRange(_rafQueue);
            _rafQueue.Clear();
            foreach (var (_, cb) in _rafRun)
                cb(ms);
            // renderer.setAnimationLoop of every renderer that set one (ThreeApp's own and the app's)
            foreach (var loop in WebGLRenderer.AnimationLoops())
                loop(ms);
        }
        foreach (var f in _onFrame.ToArray())
            f(clamped);
        if (_autoRender)
            renderer.render(scene, camera);
    }

    internal static int RequestFrame(Action<double> cb)
    {
        if (FrameDriver != null)
            return (int)BdvEngine.Js.JsTimers.requestAnimationFrame(cb);   // [web] one queue with compiled TS code
        int id = ++_rafId;
        _rafQueue.Add((id, cb));
        return id;
    }
    internal static void CancelFrame(int id)
    {
        if (FrameDriver != null)
        {
            BdvEngine.Js.JsTimers.cancelAnimationFrame(id);
            return;
        }
        _rafQueue.RemoveAll(e => e.id == id);
    }

    /// <summary>[web] Set by <c>BdvEngine.Web.WebApp</c>: runs the page's event loop each frame (timers, requestAnimationFrame
    /// callbacks — <c>window</c> / <c>THREE</c> / compiled-TS <c>JsTimers</c> share one queue — and renderer animation loops)
    /// in place of ThreeApp's own requestAnimationFrame queue. Gets the engine frame time in ms.</summary>
    internal static Action<double>? FrameDriver;
    internal static void AddResizeListener(Delegate d) => _resize.Add(d);
}

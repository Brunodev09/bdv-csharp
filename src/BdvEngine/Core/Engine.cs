using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.OpenGL.Extensions.ImGui;
using Silk.NET.Windowing;

namespace BdvEngine;

/// <summary>Boot configuration for the <see cref="Engine"/> — title, window size, target FPS,
/// and whether to show the on-screen stats overlay.</summary>
public sealed class EngineConfig
{
    public int TargetFps { get; set; } = 60;

    /// <summary>Sync presents to the display (default). Off: render as fast as the GPU allows — benchmarks, latency
    /// tests. Also the <c>--no-vsync</c> command-line flag.</summary>
    public bool VSync { get; set; } = !Environment.GetCommandLineArgs().Contains("--no-vsync");
    public bool ShowStats { get; set; } = false;
    public string Title { get; set; } = "BdvEngine";

    /// <summary>Window size in logical pixels. Silk-typed for existing code; new code sets <see cref="Width"/> and
    /// <see cref="Height"/> (the same value), so a game never imports Silk.NET.Maths.</summary>
    public Vector2D<int> Size { get; set; } = new(1600, 900);

    /// <summary>Window width in logical pixels (<see cref="Size"/>.X).</summary>
    public int Width
    {
        get => Size.X;
        set => Size = new Vector2D<int>(value, Size.Y);
    }

    /// <summary>Window height in logical pixels (<see cref="Size"/>.Y).</summary>
    public int Height
    {
        get => Size.Y;
        set => Size = new Vector2D<int>(Size.X, value);
    }

    /// <summary>If set, the engine renders <see cref="CaptureFrame"/> frames, saves a PNG here,
    /// then closes — the headless "preview" mode for AI/scripted prototyping. Usually set via the
    /// <c>--shot &lt;path&gt;</c> command-line arg through <see cref="Sketch"/>.</summary>
    public string? CapturePath
    {
        get; set;
    }

    /// <summary>Frame at which <see cref="CapturePath"/> is captured (lets the scene settle first).</summary>
    public int CaptureFrame { get; set; } = 30;

    /// <summary>Host the in-game scene editor (F1). On by default: it costs nothing until you press
    /// F1, and "the game is the editor" only works if it's always there. Turn it off for a shipped
    /// build.</summary>
    public bool Editor { get; set; } = true;

    /// <summary>Open the editor immediately instead of waiting for F1 — for screenshots and for
    /// launching straight into level-editing. Set by <c>--editor</c> through <see cref="Sketch"/>.</summary>
    public bool EditorVisible
    {
        get; set;
    }

    /// <summary>Render to an offscreen target of exactly <see cref="Size"/> (× <see cref="PixelRatio"/>)
    /// instead of the window, and report that size through <see cref="Gfx"/> / the viewport. Null =
    /// automatic: on for captures (<see cref="CapturePath"/>) whose requested size the OS would not give
    /// the window (bigger than the display). Also the <c>--offscreen</c> command-line flag or
    /// <c>BDV_OFFSCREEN=1</c>.</summary>
    public bool? Offscreen
    {
        get; set;
    }

    /// <summary>Physical pixels per logical pixel of the offscreen target (default 1: a
    /// <c>--size 1920x1080</c> capture is a 1920×1080 PNG). Also <c>--dpr N</c> / <c>BDV_DPR</c>.</summary>
    public float PixelRatio
    {
        get; set;
    }

    /// <summary>When &gt; 0, every update advances the clock by exactly this many seconds instead of
    /// the measured frame time — frame N of a capture then shows the same animation state on every
    /// run (before/after comparisons). Also settable with the <c>BDV_FIXED_DT</c> environment
    /// variable (e.g. <c>BDV_FIXED_DT=0.016666</c>) for programs that build their own config.</summary>
    public double FixedDelta
    {
        get; set;
    }

    /// <summary>When &gt; 0, render this many frames and then close cleanly (no PNG) — for self-checking
    /// programs that print their verdict. Also <c>--exit-after N</c> / <c>BDV_EXIT_AFTER</c>.
    /// (<c>--fixed-dt S</c> is the command-line form of <see cref="FixedDelta"/>.)</summary>
    public int ExitAfterFrames
    {
        get; set;
    }

    /// <summary>[webgpu] Which GPU backend renders: <see cref="Rhi.GraphicsBackend.Gl"/> (OpenGL 4.1),
    /// <see cref="Rhi.GraphicsBackend.WebGpu"/> (native wgpu; docs/WEBGPU.md) or [wave 4] <see cref="Rhi.GraphicsBackend.Auto"/>
    /// (WebGPU when it can start here, else OpenGL with one "[webgpu] unavailable" line). Initialised from the command line
    /// (<c>--gl</c> / <c>--webgpu</c>) and <c>BDV_BACKEND</c> (gl | webgpu | auto); without either it is the engine's default
    /// (<see cref="Engine.DefaultBackend"/>). Setting it in code wins over both. After <c>Run</c> starts it holds the backend
    /// actually running (<see cref="Engine.Backend"/>).</summary>
    public Rhi.GraphicsBackend GraphicsBackend { get; set; } = Engine.BackendFromEnvironment();
}

/// <summary>
/// Base class for a unified game. ONE base for 2D and 3D — the camera's projection mode decides.
/// There is NO <c>Render(Shader)</c> override: the engine owns the loop and renders the World's
/// scene itself. Author code lives in <see cref="Init"/> / <see cref="Update"/>, with optional
/// 2D screen-space drawing in <see cref="OnHud"/>.
/// </summary>
public abstract class Game
{
    /// <summary>Scene + camera + environment for this level. Assigned by the engine before Init.</summary>
    public World World { get; internal set; } = null!;

    /// <summary>Shorthand for <c>World.Camera</c>.</summary>
    public Camera Camera => World.Camera;

    public int ViewportWidth
    {
        get; internal set;
    }
    public int ViewportHeight
    {
        get; internal set;
    }

    /// <summary>The assembly with the game's own code: its scenes, data, dev views and editor extensions, which the
    /// editor reads. This class's assembly, except for a game the engine hosts: a <see cref="BdvGame.Run"/> game names
    /// its start scene's (<c>SceneHostGame</c> lives in the engine).</summary>
    public virtual System.Reflection.Assembly GameAssembly => GetType().Assembly;

    public abstract void Init();
    public abstract void Update(double deltaTime);

    /// <summary>Optional 2D screen-space pass, drawn on top of the 3D scene each frame. Issue
    /// <c>SpriteBatcher.*</c> / <c>Draw.*</c> calls here — proves the 2D lane coexists with 3D in
    /// one engine. (Phase 8 lets 2D sprites live in the scene graph as billboards too.)</summary>
    public virtual void OnHud()
    {
    }

    /// <summary>2D immediate-mode render hook (parity with the old 2D <c>Game</c>). Called once per
    /// frame when the camera is <see cref="ProjectionMode.Orthographic"/>, with the default sprite
    /// shader bound and the camera's ortho projection set. Draw via <c>SpriteBatcher</c> / <c>Draw</c>
    /// / <c>Scene.Render(shader)</c>. No-op for 3D games (the engine renders the scene's meshes).</summary>
    public virtual void Render(Shader shader)
    {
    }

    /// <summary>Fired after the window resizes.</summary>
    public virtual void OnResize()
    {
    }

    public virtual void OnShutdown()
    {
    }
}

/// <summary>
/// The one unified engine. Owns the window / GL / input / render loop AND the <see cref="World"/>,
/// so the game never pumps the scene or writes a render call. Subsumes both the old <c>Engine</c>
/// and <c>Engine3D</c>. Each frame: update → rebake transforms → 3D pass (lit, depth-tested) →
/// 2D pass (screen-space sprites) → ImGui overlay.
/// </summary>
public sealed partial class Engine
{
    private IWindow _window = null!;
    private GL _gl = null!;
    /// <summary>[webgpu] The backend-neutral context the world's passes draw through (forwards to <see cref="_gl"/> on GL).</summary>
    private GfxContext _ctx = null!;
    private IInputContext _input = null!;
    private MeshRenderer _meshRenderer = null!;
    // Built in Load(), not in a field initializer: it captures Gfx.Gl, which doesn't exist until
    // the GL context is created.
    private PostProcess _postFx = null!;
    private FramePipeline? _pipeline;   // [pipeline]
    private DefaultShader _defaultShader = null!;   // 2D sprite shader for the ortho render path
    private ImGuiController _imgui = null!;
    private static readonly System.Reflection.FieldInfo? ImGuiWindowW = typeof(ImGuiController).GetField("_windowWidth", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic),
                                                         ImGuiWindowH = typeof(ImGuiController).GetField("_windowHeight", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
    // [perf] Silk's ImGuiController.Render, split so an empty frame skips the draw: the controller backs up and restores
    // ~25 pieces of GL state (a dozen glGet round trips) every frame even when ImGui has nothing to draw.
    private static readonly Action<ImGuiController>? ImGuiEndFrame = MakeImGuiEndFrame();
    private static readonly Action<ImGuiController, ImDrawDataPtr>? ImGuiDraw = MakeImGuiDraw();
    private static Action<ImGuiController>? MakeImGuiEndFrame()
    {
        var f = typeof(ImGuiController).GetField("_frameBegun", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (f is null || f.FieldType != typeof(bool))
            return null;
        var c = System.Linq.Expressions.Expression.Parameter(typeof(ImGuiController));
        return System.Linq.Expressions.Expression.Lambda<Action<ImGuiController>>(
            System.Linq.Expressions.Expression.Assign(System.Linq.Expressions.Expression.Field(c, f), System.Linq.Expressions.Expression.Constant(false)), c).Compile();
    }
    private static Action<ImGuiController, ImDrawDataPtr>? MakeImGuiDraw()
    {
        var m = typeof(ImGuiController).GetMethod("RenderImDrawData", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, new[] { typeof(ImDrawDataPtr) });
        try
        {
            return m is null ? null : (Action<ImGuiController, ImDrawDataPtr>)Delegate.CreateDelegate(typeof(Action<ImGuiController, ImDrawDataPtr>), m);
        }
        catch (ArgumentException) { return null; }
    }
    /// <summary>[perf] <c>_imgui.Render()</c> right after <c>_imgui.Update</c> on the same ImGui context: ends the ImGui
    /// frame and draws it, unless it drew nothing.</summary>
    private void RenderImGuiFrame()
    {
        if (ImGuiEndFrame is null || ImGuiDraw is null)
        {
            _imgui.Render();
            return;
        }
        ImGuiEndFrame(_imgui);
        ImGui.Render();
        var dd = ImGui.GetDrawData();
        if (dd.CmdListsCount > 0 && dd.TotalVtxCount > 0)
            ImGuiDraw(_imgui, dd);
    }
    private readonly Game _game;
    private readonly EngineConfig _config;
    private readonly World _world = new();

    public int CurrentFps
    {
        get; private set;
    }
    public int CurrentDrawCalls
    {
        get; private set;
    }

    /// <summary>The engine running in this process (this run, under the live host), or null before <see cref="Run"/>.</summary>
    public static Engine? Current
    {
        get; private set;
    }
    /// <summary>The world this engine runs (scene, camera, environment).</summary>
    public World World => _world;
    /// <summary>The game this engine runs.</summary>
    public Game Game => _game;

    // (Engine.Editor and Engine.EditorShell, the in-game scene editor and the docked editor: extension members of the
    // BdvEngine.Editor plugin, Editor/EngineEditorExtensions.cs)

    private double _fpsTimer;
    private int _frameCount;
    private int _captureFrame;

    /// <summary>[editor-save] The sketch file of a <see cref="Sketch.Run"/> program (null for projects): its saved overrides
    /// live next to it.</summary>
    internal static string? SketchFile;

    public Engine(Game game, EngineConfig? config = null)
    {
        _game = game;
        _config = config ?? new EngineConfig();
        _fixedDelta = _config.FixedDelta;
        ProcessMemory.TraceFromEnvironment();   // [malleus-perf2] BDV_MEM_TRACE=ms: the memory timeline (loading peaks)
        MemCensus.FromEnvironment();   // [malleus-memdiet] BDV_MEM_CENSUS=…: where the memory goes (diagnostics)
        GcHygiene.StartWatch();   // [malleus-memdiet] dead long-lived data of play goes back (background gen-2 collections)
        if (_fixedDelta <= 0 && double.TryParse(Environment.GetEnvironmentVariable("BDV_FIXED_DT"),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fdt))
            _fixedDelta = fdt;
        // One-shot conveniences that need no game code: --fixed-dt S, --exit-after N (BDV_EXIT_AFTER).
        var argv = BdvEngine.Dev.LiveHosting.CommandLineArgs();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        int fi = Array.IndexOf(argv, "--fixed-dt");
        if (_fixedDelta <= 0 && fi >= 0 && fi + 1 < argv.Length
            && double.TryParse(argv[fi + 1], System.Globalization.NumberStyles.Float, inv, out var adt))
            _fixedDelta = adt;
        ActiveFixedDelta = _fixedDelta > 0 ? _fixedDelta : 0;
        _exitAfter = _config.ExitAfterFrames;
        int ei = Array.IndexOf(argv, "--exit-after");
        if (_exitAfter <= 0 && ei >= 0 && ei + 1 < argv.Length && int.TryParse(argv[ei + 1], out var ea))
            _exitAfter = ea;
        if (_exitAfter <= 0 && int.TryParse(Environment.GetEnvironmentVariable("BDV_EXIT_AFTER"), out var eea))
            _exitAfter = eea;
        // [webgpu] --present-capture <png> [--present-capture-frame N] / BDV_PRESENT_CAPTURE(_FRAME): the image handed to the OS
        int pc = Array.IndexOf(argv, "--present-capture");
        _presentCapturePath = pc >= 0 && pc + 1 < argv.Length ? argv[pc + 1] : Environment.GetEnvironmentVariable("BDV_PRESENT_CAPTURE") is { Length: > 0 } pe ? pe : null;
        int pf = Array.IndexOf(argv, "--present-capture-frame");
        _presentCaptureFrame = pf >= 0 && pf + 1 < argv.Length && int.TryParse(argv[pf + 1], out var pfn) ? pfn
            : int.TryParse(Environment.GetEnvironmentVariable("BDV_PRESENT_CAPTURE_FRAME"), out var pfe) ? pfe
            : _config.CapturePath != null ? _config.CaptureFrame : 30;
    }

    // ── [webgpu] present capture (both backends): the exact image handed to the OS at present time ──
    private readonly string? _presentCapturePath;
    private readonly int _presentCaptureFrame;
    private bool PresentCaptureNow => _presentCapturePath != null && _framesRendered == _presentCaptureFrame && !_hosted;

    private static void SavePresentCapture(string path, byte[] rgbaTopFirst, int w, int h, string backend)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        PngWriter.SavePng(path, w, h, rgbaTopFirst);
        Console.WriteLine($"[present-capture] saved {path} ({w}x{h}) [{backend}]");
    }

    /// <summary>GL: read the window's default framebuffer just before the swap (what the OS composites).</summary>
    private unsafe void CapturePresentGl()
    {
        var win = _window.FramebufferSize;
        int w = win.X, h = win.Y;
        if (w <= 0 || h <= 0)
        {
            Console.WriteLine("[present-capture] unavailable: no window framebuffer");
            return;
        }
        _gl.GetInteger(GetPName.ReadFramebufferBinding, out int prevRead);
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, 0);
        _gl.PixelStore(PixelStoreParameter.PackAlignment, 1);
        var px = new byte[w * h * 4];
        fixed (byte* p = px)
            _gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, (uint)prevRead);
        var flipped = new byte[px.Length];
        for (int row = 0; row < h; row++)
            Array.Copy(px, (h - 1 - row) * w * 4, flipped, row * w * 4, w * 4);
        SavePresentCapture(_presentCapturePath!, flipped, w, h, "gl");
    }

    private readonly double _fixedDelta;
    private float? _engineShaderTime;   // the u_time this engine last set under --fixed-dt (TickGame)
    private readonly int _exitAfter;
    private int _framesRendered;
    private static volatile bool _quitRequested;

    /// <summary>Ask the running engine to close its window at the start of the next update (a clean exit: the frame
    /// loop ends and <see cref="Run"/> returns). Callable from any code (a web page's <c>window.close()</c>).</summary>
    public static void Quit() => _quitRequested = true;

    private static volatile int _fullscreenRequest;   // 0 none, 1 enter, 2 leave
    /// <summary>Ask the running engine to enter / leave fullscreen at the start of the next update (the DOM's
    /// <c>requestFullscreen()</c> / <c>document.exitFullscreen()</c>). Ignored by headless captures and hosted windows.</summary>
    public static void RequestFullscreen(bool on) => _fullscreenRequest = on ? 1 : 2;
    /// <summary>Whether the engine's window is fullscreen (as last requested; on macOS also when the player entered or left the
    /// system's full screen with the green button / Ctrl+Cmd+F).</summary>
    public static bool IsFullscreen
    {
        get; private set;
    }
    private int _fullscreenLogIn;   // [fontsharp] frames until the fullscreen switch is logged
    private int _macFsSettle;       // [fontsharp] frames the macOS full-screen transition may take before the window's state is read again

    /// <summary>
    /// [fontsharp] Full screen as macOS does it for every app (Chrome's View › Enter Full Screen, the green button): the window
    /// gets its own Space at the screen's size in points, the display keeps its mode and the window its Retina backing scale,
    /// so the frame stays 1:1 with what the OS shows. GLFW's monitor full screen (Silk <c>WindowState.Fullscreen</c>) switched
    /// this MacBook Air's display to a 1920×1200 non-Retina mode instead: the game drew a ×1 frame the panel then scaled up —
    /// every text edge blurred (measured 2026-12-07: "fullscreen on: window 1920x1200 pt, framebuffer 1920x1200 px (x1)").
    /// False when the window has no Cocoa handle (not macOS) or <c>BDV_FULLSCREEN=glfw</c> (the old way, for A/B runs): the caller
    /// uses Silk's state then.
    /// </summary>
    private bool MacSetFullscreen(bool on)
    {
        if (!OperatingSystem.IsMacOS() || GlfwFullscreen)
            return false;
        var ns = NsWindow();
        if (ns == 0)
            return false;
        // the window must be allowed into full screen (GLFW sets this for resizable windows only)
        long cb = (long)ObjcSend(ns, sel_registerName("collectionBehavior"));
        const long Primary = 1 << 7, Auxiliary = 1 << 8, None = 1 << 9;
        long want = (cb & ~(Auxiliary | None)) | Primary;
        if (want != cb)
            ObjcSendLong(ns, sel_registerName("setCollectionBehavior:"), want);
        if (MacIsFullscreen(ns) != on)
            ObjcSendPtr(ns, sel_registerName("toggleFullScreen:"), IntPtr.Zero);
        _macFsSettle = 120;
        return true;
    }

    private static readonly bool GlfwFullscreen = Environment.GetEnvironmentVariable("BDV_FULLSCREEN") == "glfw";
    private IntPtr _nsWindow; private IView? _nsWindowOf;
    /// <summary>[fontsharp] The window's NSWindow (looked up once per window: Silk's Native builds a new object per call).</summary>
    private IntPtr NsWindow()
    {
        if (!ReferenceEquals(_nsWindowOf, _window) || _nsWindow == 0)
        {
            _nsWindowOf = _window;
            _nsWindow = _window?.Native?.Cocoa is { } c ? c : 0;
        }
        return _nsWindow;
    }
    private static IntPtr _selStyleMask;
    /// <summary>[fontsharp] The window is in macOS full screen (NSWindowStyleMaskFullScreen).</summary>
    private static bool MacIsFullscreen(IntPtr nsWindow)
    {
        if (_selStyleMask == 0)
            _selStyleMask = sel_registerName("styleMask");
        return ((long)ObjcSend(nsWindow, _selStyleMask) & (1L << 14)) != 0;
    }

    /// <summary>[fontsharp] Each update on macOS: <see cref="IsFullscreen"/> follows the window (the player may leave full screen
    /// with the green button); a transition just asked for is given time to start before the window is believed again.</summary>
    private void MacTrackFullscreen()
    {
        if (!OperatingSystem.IsMacOS() || _hosted || GlfwFullscreen)
            return;
        var ns = NsWindow();
        if (ns == 0)
            return;
        bool fs = MacIsFullscreen(ns);
        if (_macFsSettle > 0)
        {
            if (fs == IsFullscreen)
                _macFsSettle = 0;
            else
            {
                _macFsSettle--;
                return;
            }
        }
        if (fs != IsFullscreen)
        {
            IsFullscreen = fs;
            _fullscreenLogIn = 60;
        }
    }

    /// <summary>The refresh rate (Hz) of the monitor the window opened on, when the platform reports one (else 0) — the
    /// vsync interval a page's requestAnimationFrame clock snaps to (Web/WebApp.cs WebClock).</summary>
    public static double DisplayRefreshHz
    {
        get; private set;
    }
    /// <summary>Frames rendered so far (during a frame's update: the previous frame's count).</summary>
    public static int FramesRendered
    {
        get; private set;
    }
    /// <summary>[malleus-procleak] (2026-11-18) The last rendered frame that ran an ImGui frame (the editor's: EditorImGuiBegin).
    /// ImGui drains its input-event queue only in its own NewFrame, and a game without the editor never starts one: every key
    /// the player pressed, and every key a test injected, stayed queued for good (a test caught in a loop of key presses filled
    /// it to 7.8 GB, and the OS killed the game).</summary>
    internal static int ImGuiFrameAt = int.MinValue / 2;
    /// <summary>[malleus-procleak] ImGui takes input only while its frames run (this frame or the last two).</summary>
    public static bool ImGuiTakesInput => FramesRendered - ImGuiFrameAt <= 2;
    /// <summary>The main thread's work in the last frame before it waited for the display (update + render up to the
    /// swap-chain acquire on WebGPU, to the buffer swap on GL), ms. What an idle period (requestIdleCallback) has left of
    /// the refresh interval.</summary>
    public static double LastFrameWorkMs
    {
        get; internal set;
    }
    /// <summary>The render part of <see cref="LastFrameWorkMs"/> (render start → acquire / swap), ms.</summary>
    public static double LastRenderWorkMs
    {
        get; internal set;
    }
    /// <summary>Wall time since the current frame's update began, ms (0 outside a frame).</summary>
    public static double FrameElapsedMs => _frameStartStatic == 0 ? 0 : Stopwatch.GetElapsedTime(_frameStartStatic).TotalMilliseconds;
    private static long _frameStartStatic, _renderStartStatic;
    /// <summary>Whether the running engine presents with vsync (false under --no-vsync / --bench).</summary>
    public static bool VSyncActive
    {
        get; private set;
    }
    private void ReadDisplayRefresh()
    {
        VSyncActive = _config.VSync && !Benchmarking;
        try
        {
            var hz = _window.Monitor?.VideoMode.RefreshRate;
            DisplayRefreshHz = hz is > 0 ? hz.Value : 0;
        }
        catch { DisplayRefreshHz = 0; }
    }

    /// <summary>The fixed per-frame step in seconds when one is active (<c>--fixed-dt</c> / <c>BDV_FIXED_DT</c> /
    /// <see cref="EngineConfig.FixedDelta"/>), else 0.</summary>
    public static double ActiveFixedDelta
    {
        get; private set;
    }

    public void Run()
    {
        Current = this;
        // [malleus-perf] the main (render) thread runs at the user-interactive QoS class: under machine-wide contention it is
        // not starved by default-class work, and its short sleeps (the GPU fence poll) are not coalesced (Core/ThreadQos.cs)
        ThreadQos.Set(QosClass.UserInteractive);
        BdvEngine.Dev.EvalService.EngineStarted();   // [console] the main thread; F12 console for native games under a host
        // [wyrdmark-editor] BDV_STATUS_PORT=N in a plain run (no live host): the editor's /editor/* API, /eval and /status on
        // localhost:N (WebStatus, as a web page's --status-port) — tools and gates drive a game's in-process editor (--editor)
        if (BdvEngine.Dev.LiveHosting.Host == null && int.TryParse(Environment.GetEnvironmentVariable("BDV_STATUS_PORT"), out var statusPort) && statusPort > 0)
            WebHooks.StartStatusEndpoint?.Invoke(statusPort);
        // Under the live host (tools/Live) the host owns the window and the frame loop.
        if (BdvEngine.Dev.LiveHosting.Host is { } liveHost)
        {
            // [wave 4] StartWebGpu: the backend is decided (and the WebGPU device made) before any window exists
            if (StartWebGpu(hosted: true))
                RunHostedWebGpu(liveHost);   // [wave 3] Dev/Engine.Live.WebGpu.cs
            else
                RunHosted(liveHost);
            return;
        }
        if (StartWebGpu(hosted: false))
        {
            RunWebGpu();   // [webgpu] Core/Engine.WebGpu.cs
            if (!_webGpuFellBack)
                return;   // [wave 4] the window's own surface failed on an automatic start: GL below
        }
        RunGl();
    }

    /// <summary><c>--hidden</c> / <c>BDV_HIDDEN=1</c>: the window is created invisible (and the app stays out of the Dock), as
    /// <c>--bench</c> does — for automated runs: offscreen rendering, <c>--shot</c>, <c>/status</c>, the editor's HTTP API and
    /// captures work the same, nothing shows on the user's screen. A run asked for <c>--present-capture</c> (the image handed to
    /// the OS) still shows its window.</summary>
    public static bool Hidden { get; } = DecideHidden();

    private static bool DecideHidden()
    {
        string[] argv;
        try
        {
            argv = BdvEngine.Dev.LiveHosting.CommandLineArgs();
        }
        catch { argv = Environment.GetCommandLineArgs(); }
        if (Array.IndexOf(argv, "--present-capture") >= 0 || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BDV_PRESENT_CAPTURE")))
            return false;
        if (Array.IndexOf(argv, "--hidden") >= 0)
            return true;
        return Environment.GetEnvironmentVariable("BDV_HIDDEN") is "1" or "true" or "yes";
    }

    private long _hiddenPace;
    /// <summary>A hidden window is not paced by the display (nothing is presented): keep its frames at the display's rate, as
    /// a visible run's vsync would (real-time games then step as they do on screen; a long-lived hidden run doesn't spin).</summary>
    private void PaceHidden()
    {
        double hz = DisplayRefreshHz > 0 ? DisplayRefreshHz : 60;
        long period = (long)(Stopwatch.Frequency / hz);
        long now = Stopwatch.GetTimestamp();
        if (_hiddenPace != 0)
        {
            long due = _hiddenPace + period;
            long wait = due - now;
            if (wait > 0)
            {
                double ms = wait * 1000.0 / Stopwatch.Frequency;
                if (ms > 1.5)
                    Thread.Sleep((int)(ms - 1));
                while (Stopwatch.GetTimestamp() < due)
                    Thread.SpinWait(64);
                now = due;
            }
            else if (-wait > period * 4)
                now = Stopwatch.GetTimestamp();   // far behind (a slow frame): don't try to catch up
        }
        _hiddenPace = now;
    }

    /// <summary>macOS: an app with no Dock icon and no menu bar of its own (a hidden run never takes focus).</summary>
    internal static void HideFromDock()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        try
        {
            var app = ObjcSend(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            if (app != IntPtr.Zero)
                ObjcSendLong(app, sel_registerName("setActivationPolicy:"), 1);   // NSApplicationActivationPolicyAccessory
        }
        catch { /* cosmetic */ }
    }
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.dylib")] private static extern IntPtr objc_getClass(string name);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.dylib")] private static extern IntPtr sel_registerName(string name);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")] private static extern IntPtr ObjcSend(IntPtr receiver, IntPtr selector);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")] private static extern IntPtr ObjcSendLong(IntPtr receiver, IntPtr selector, long arg);
    [System.Runtime.InteropServices.DllImport("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")] private static extern IntPtr ObjcSendPtr(IntPtr receiver, IntPtr selector, IntPtr arg);

    private void RunGl()
    {
        var options = WindowOptions.Default;
        options.Title = _config.Title;
        options.Size = _config.Size;
        options.API = new GraphicsAPI(
            ContextAPI.OpenGL, ContextProfile.Core,
            ContextFlags.ForwardCompatible | ContextFlags.Debug,
            new APIVersion(4, 1));
        options.PreferredDepthBufferBits = 24;
        options.VSync = _config.VSync;
        options.FramesPerSecond = 0;
        options.UpdatesPerSecond = 0;
        if (Benchmarking)
        {
            options.IsVisible = false;
            options.ShouldSwapAutomatically = false;
            options.VSync = false;
        }   // --bench: uncapped, unpaced by the compositor
        if (Hidden)
            options.IsVisible = false;   // --hidden / BDV_HIDDEN=1: automated runs never show a window (Dock: OnLoad)

        _window = Window.Create(options);
        _window.Load += OnLoad;
        _window.Update += OnUpdate;
        _window.Render += OnRender;
        _window.Resize += _ => _game.OnResize();
        _window.Closing += OnClosing;
        _window.Run();
    }

    private void OnLoad()
    {
        _shutDown = false;   // [wyrdmark-lead] a window that opens again (a hosted re-run) runs its frames
        if (Hidden && !_hosted)
            HideFromDock();   // (after the windowing library made this a regular app)
        ReadDisplayRefresh();
        _gl = GL.GetApi(_window);
        Gfx.Gl = _gl;
        _ctx = Gfx.Ctx;
        _input = _hostInput ?? _window.CreateInput();
        InputManager.Initialize(_input);
        InputManager.AttachWindow(_inputView ?? _window);   // [focus] window blur / focus for the DOM
        AssetManager.Init();
        AudioManager.Init();
        Registrations.RegisterDefaults();

        Console.WriteLine($"GL_VERSION:  {_gl.GetStringS(StringName.Version)}");
        Console.WriteLine($"GL_RENDERER: {_gl.GetStringS(StringName.Renderer)}");

        _gl.Enable(EnableCap.Blend);
        _gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        _gl.Enable(EnableCap.CullFace);
        _gl.CullFace(TriangleFace.Back);

        _meshRenderer = new MeshRenderer();
        _postFx = new PostProcess();
        _defaultShader = new DefaultShader();

        _imgui = new ImGuiController(_gl, _hostView ?? _window, _input, null, EditorConfigureImGui);   // [editor] fonts/docking when the editor starts open
        // [wave 3] GL editor shortcuts: ImGui 1.91 needs ImGuiMod_* key events (Silk 2.23 never sends them)
        if (_input.Keyboards.Count > 0)
        {
            var mods = new Rhi.ImGuiModifierKeys();
            _input.Keyboards[0].KeyDown += (_, k, _) => mods.OnKey(ImGui.GetIO(), k, true);
            _input.Keyboards[0].KeyUp += (_, k, _) => mods.OnKey(ImGui.GetIO(), k, false);
        }
        UI.ApplyDefaultStyle();
        EditorLoad();   // [editor] Editor/Engine.Editor.cs — the docked editor (F1 / --editor / tools/bdv-editor)

        _game.World = _world;
        PublishStartPixelRatio();
        // [editor-save] the project's saved inspector edits (editor/overrides.json)
        EditorHooks.InitOverrides?.Invoke(SketchFile);
        _game.Init();
        _world.Scene.Load();   // GL context exists now — safe to upload meshes/textures
    }

    private long _frameStartTicks;
    /// <summary>[wyrdmark-lead 2026-11-28] Set first thing by the Closing handlers. <c>_window.Close()</c> raises Closing
    /// SYNCHRONOUSLY (the GPU device is disposed inside it), so code later in the same frame — OnUpdate's finally (frame-end
    /// services, <see cref="GpuUploads.Pump"/>), a render callback — must not touch the GPU any more: wgpu-native aborts the
    /// process on a released device ("invalid device" in wgpuDeviceCreateBuffer, a panic that cannot unwind) whenever streamed
    /// uploads were still queued at quit (crash reports 2026-11-28 04:22 / 05:30 / 08:25, all after --bench / quit).</summary>
    private bool _shutDown;

    private void OnUpdate(double delta)
    {
        if (_shutDown)
            return;
        if (Hidden && !Benchmarking && !_hosted && _config.VSync)
            PaceHidden();
        // [malleus-perf] --bench: the frames before the app is ready (its loading screen) are paced at the display rate too —
        // unpaced, the main thread spun at hundreds of loading frames a second, taking a core (and the GPU) from the loading
        // work itself (a browser paces its loading frames at vsync as well). Measured frames stay unpaced.
        else if (Hidden && Benchmarking && !_hosted && _bReadyTs < 0)
            PaceHidden();
        _frameStartTicks = Stopwatch.GetTimestamp();
        _frameStartStatic = _frameStartTicks;
        FrameLog.Mark(FrameLog.P.UpdStart);
        RaiseFrameBegin();   // [net] Engine.Frame.cs: per-frame services before the game's tick (NetSession: receive)
        try
        {
            OnUpdateCore(delta);
        }
        finally { if (!_shutDown) { RaiseFrameEnd(); GpuUploads.Pump(); } FrameLog.Mark(FrameLog.P.UpdEnd); }   // [net] … and after it (send); [wyrdmark-streaming] budgeted uploads of streamed content (after the streamers built, before rendering)
    }

    /// <summary>[malleus-perf] <c>BDV_GC_STRESS=N</c>: every N frames, between frames, a blocking compacting collection with the
    /// large-object heap compacted too (what a game does after loading: MALLEUS's terrain, villages, flora) — moves every
    /// managed array. A renderer that kept a raw pointer into managed memory across frames, or a pass across a call that
    /// ended it, fails under it (tools/check_gcstress.cs).</summary>
    private static readonly int GcStressEvery = int.TryParse(Environment.GetEnvironmentVariable("BDV_GC_STRESS"), out var gcs) ? gcs : 0;
    private long _gcStressFrame;

    private void OnUpdateCore(double delta)
    {
        if (GcStressEvery > 0 && ++_gcStressFrame % GcStressEvery == 0)   // [malleus-perf]
        {
            System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        Shader.InvalidateCurrentProgram();   // [perf] nothing outside Shader may have left a program bound between frames
        BdvEngine.Dev.EvalService.Pump();   // [console] C# evals: start / resume / finish them between frames (idle: 3 int reads)
        // /editor/* requests of a web page's --status-port endpoint (none: one test)
        WebHooks.DrainStatusRequests?.Invoke();
        if (Benchmarking && BenchFrameStart())
            return;
        if (_exitAfter > 0 && _framesRendered >= _exitAfter)
        {
            _window.Close();
            return;
        }   // --exit-after N
        if (_quitRequested)
        {
            _quitRequested = false;
            _window.Close();
            return;
        }            // Engine.Quit()
        if (_fullscreenRequest != 0)                                                          // Engine.RequestFullscreen()
        {
            bool on = _fullscreenRequest == 1;
            _fullscreenRequest = 0;
            if (on != IsFullscreen && !Benchmarking && _presentCapturePath == null && _window.IsVisible)
            {
                try
                {
                    // [fontsharp] macOS: the system's full screen (MacSetFullscreen), never a display-mode switch
                    if (!MacSetFullscreen(on))
                        _window.WindowState = on ? WindowState.Fullscreen : WindowState.Normal;
                    IsFullscreen = on;
                    _fullscreenLogIn = 90;   // (the macOS transition animates for ~0.7 s)
                }
                catch (Exception e) { Console.WriteLine("[engine] fullscreen: " + e.Message); }
            }
        }
        else if (_window.IsVisible)
            MacTrackFullscreen();   // [fontsharp]
        if (_fullscreenLogIn > 0 && --_fullscreenLogIn == 0)   // [fontsharp] what the switch gave: the window's points, pixels and ratio
        {
            var ws = _window.Size;
            var wf = _window.FramebufferSize;
            Console.WriteLine($"[engine] fullscreen {(IsFullscreen ? "on" : "off")}: window {ws.X}x{ws.Y} pt, framebuffer {wf.X}x{wf.Y} px (x{(ws.X > 0 ? wf.X / (float)ws.X : 0):0.##}), drawing {Gfx.FramebufferWidth}x{Gfx.FramebufferHeight} px");
        }
        if (_fixedDelta > 0)
            delta = _fixedDelta;   // deterministic captures (BDV_FIXED_DT / EngineConfig.FixedDelta)
        // [editor-save] nodes built since the last frame (Init, render, the editor) get their saved values
        EditorHooks.PumpOverrides?.Invoke(_world);
        if (EditorUpdate(delta))
            return;   // [editor] the editor ran 0..n game ticks (play / pause / step / time scale)
        // [console] time control: Time.Paused / Time.Scale / Time.Step (the editor's own play state combines with them)
        int steps = Time.TakeSteps();
        if (!Time.Paused && Time.Scale > 0f)
            TickGame(Time.Scale == 1f ? delta : delta * Time.Scale);
        for (int i = 0; i < steps; i++)
            TickGame(StepDelta);
        InputManager.EndFrame();
        if (Benchmarking)
            BenchUpdateEnd();
    }

    /// <summary>[console] The length of one <see cref="Time.Step"/> tick: the fixed step when there is one, else 1/60 s.</summary>
    internal double StepDelta => _fixedDelta > 0 ? _fixedDelta : 1.0 / 60.0;

    /// <summary>One game tick: clock, audio, tweens, game logic, scene behaviours, camera controls. The
    /// editor calls it 0..n times per frame (pause / step / time scale); otherwise once per update.</summary>
    private void TickGame(double delta)
    {
        Time.Advance(delta);
        // [webgpu wave 2] --fixed-dt also drives shader time (u_time of GlslMeshShader materials / surface hooks): a capture
        // that animates on it is then the same on a fast and a slow run, on either backend. Code that sets TimeOverride
        // itself keeps control (the engine only advances a value it set).
        if (_fixedDelta > 0 && (GlslMeshShader.TimeOverride == null || GlslMeshShader.TimeOverride == _engineShaderTime))
            GlslMeshShader.TimeOverride = _engineShaderTime = (float)Time.Total;
        MessageBus.Update(delta);
        // Ears follow the camera by default. Done before AudioManager.Update so a source that
        // finishes this frame was still mixed against a current listener.
        if (AudioManager.AutoListenerFromCamera)
        {
            var cam = _world.Camera;
            AudioManager.SetListener(cam.Position, cam.Target - cam.Position, cam.Up);
        }
        AudioManager.Update();

        var size = EditorViewportSize() ?? (_offscreen ? new Vector2D<int>(_offW, _offH) : _window.Size);   // [editor] the Viewport panel's size
        _game.ViewportWidth = size.X;
        _game.ViewportHeight = size.Y;

        BdvEngine.Gui.Tweens.Update(delta);          // tweens/timers (UI and gameplay) advance before game logic (the DOM: the exact dt)
        _game.Update(delta);
        _world.Scene.Update(delta);            // runs behaviors + components
        // [editor-save] what this tick built gets its saved values before it is drawn
        EditorHooks.PumpOverrides?.Invoke(_world);
        // Controls run last so a camera that follows something (a first-person eye on a player the
        // game just moved) renders this frame's position instead of trailing it by one frame.
        _world.Camera.UpdateControls(delta);
    }

    private void OnRender(double delta)
    {
        if (_shutDown)
            return;   // [wyrdmark-lead] the window closed earlier this frame: the device is gone
        FrameLog.Mark(FrameLog.P.RenStart);
        _renderStartStatic = Stopwatch.GetTimestamp();
        try
        {
            OnRenderCore(delta);
        }
        finally
        {
            FrameLog.Mark(FrameLog.P.End);   // (GL: Silk swaps right after)
            if (_frameStartTicks != 0 && _rhiGl == null)
            {
                LastFrameWorkMs = Stopwatch.GetElapsedTime(_frameStartTicks).TotalMilliseconds;
                LastRenderWorkMs = Stopwatch.GetElapsedTime(_renderStartStatic).TotalMilliseconds;
            }
        }
    }

    private void OnRenderCore(double delta)
    {
        if (Benchmarking)
            BenchRenderStart();
        GLStats.Reset();
        Gfx.Ctx?.DrainDeferredDeletes();   // [malleus-glue2] GL objects released from worker threads (GfxContext)

        _framesRendered++;
        FramesRendered = _framesRendered;
        _frameCount++;
        _fpsTimer += delta;
        if (_fpsTimer >= 1.0)
        {
            CurrentFps = _frameCount;
            _frameCount = 0;
            _fpsTimer -= 1.0;
        }

        if (!_offDecided)
            DecideOffscreen();
        var size = _window.Size;
        var fb = _window.FramebufferSize;
        if (_offscreen)
        {
            size = new Vector2D<int>(_offW, _offH);
            fb = new Vector2D<int>(_offFbW, _offFbH);
            _gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        }
        Gfx.IsOffscreen = _offscreen;
        Gfx.WindowWidth = size.X;
        Gfx.WindowHeight = size.Y;
        Gfx.FramebufferWidth = fb.X;
        Gfx.FramebufferHeight = fb.Y;

        if (EditorRender(delta, size, fb))
        {
            FinishFrame(fb);
            return;
        }   // [editor] game → Viewport panel, then the editor UI
        bool gpuT = BdvEngine.Graphics.GpuPassTimes.Begin();
        RenderWorld(_world.Camera, size, fb, hud: true);
        if (gpuT)
            BdvEngine.Graphics.GpuPassTimes.End("engine frame: the screen render (scene / composer output, post, HUD)");
        BdvEngine.Graphics.GpuPassTimes.FrameEnd();

        // ── ImGui overlay ──
        var io = ImGui.GetIO();
        io.DisplaySize = new Vector2(size.X, size.Y);
        io.DisplayFramebufferScale = new Vector2(fb.X / (float)size.X, fb.Y / (float)size.Y);
        // Silk's controller sizes ImGui from the window it was made with; an offscreen target of another size
        // (non-hosted --offscreen) needs the target's size instead, or the stats box lands off-image.
        bool offTarget = _offscreen && !_hosted;
        if (offTarget)
        {
            ImGuiWindowW?.SetValue(_imgui, size.X);
            ImGuiWindowH?.SetValue(_imgui, size.Y);
        }
        _imgui.Update((float)delta);
        if (offTarget)
            io.DisplayFramebufferScale = new Vector2(fb.X / (float)size.X, fb.Y / (float)size.Y);
        UI.Render(size.X, size.Y);
        _editorPlugin?.DrawSceneEditor(_world, size.X, size.Y);

        // Publish pointer/keyboard ownership for the NEXT update tick, so camera controllers and
        // gameplay don't fight the editor's panels and gizmo.
        InputManager.UiWantsMouse = io.WantCaptureMouse || (_editorPlugin?.IsManipulating ?? false)
                                    || BdvEngine.Gui.Root.AnyWantsPointer;   // over game UI or carrying an item
        BdvEngine.Gui.Root.AnyWantsPointer = false;   // re-asserted by every Root that updates next frame
        InputManager.UiWantsKeyboard = io.WantCaptureKeyboard || BdvEngine.Gui.Root.AnyWantsKeyboard;
        BdvEngine.Gui.Root.AnyWantsKeyboard = false;   // re-asserted by every Root that updates next frame
        if (_config.ShowStats)
            DrawStatsOverlay(size.X, size.Y, _editorPlugin?.Visible == true);
        if (_hosted)
            DrawLiveOverlay(size.X, size.Y);   // live host: compile errors over the last good build
        if (BdvEngine.Dev.DevConsole.Enabled)
            BdvEngine.Dev.DevConsole.DrawOverlay(size.X, size.Y);   // F12 overlay console (TS run-time console)
        RenderImGuiFrame();
        Shader.InvalidateCurrentProgram();   // [perf] ImGui binds its own program
        EditorAfterImGui();   // [editor] font atlas changes happen between frames
        FinishFrame(fb);
    }

    /// <summary>The world's passes for one frame into the currently bound "screen" (<see cref="Gfx.DefaultFramebuffer"/>):
    /// clear to the sky, scene (with post-processing), the immediate-mode pass, and — when <paramref name="hud"/> —
    /// the game's screen-space <see cref="Game.OnHud"/>. <paramref name="cam"/> is the world camera, or the
    /// editor's free camera when the editor views the scene through it.</summary>
    private void RenderWorld(Camera cam, Vector2D<int> size, Vector2D<int> fb, bool hud)
    {
        _ctx.Viewport(0, 0, (uint)fb.X, (uint)fb.Y);
        _ctx.DepthMask(true);
        var sky = _world.Environment.Sky;
        _ctx.ClearColor(sky.X, sky.Y, sky.Z, 1f);
        _ctx.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        // Rebake transforms AFTER all updates so mutations this frame render THIS frame.
        _world.Scene.RebakeMatrices();
        // (the editor's free camera, when it views the scene, replaces the world camera for rendering only)

        // ── ONE render path for 2D and 3D. Ortho vs perspective is only the camera's projection,
        //    not a branch. Every frame: (1) the scene renderer draws the scene's meshes/billboards
        //    — empty for a pure-2D game; (2) the immediate-mode Render(shader) hook draws in the
        //    camera's projection — empty for a pure-3D game; (3) a screen-space overlay (OnHud).
        //    A game populates whichever hook(s) it uses; the engine never asks "is this 2D or 3D".

        var proj = cam.ProjectionMatrix(size.X, size.Y);

        // (1) Scene pass — meshes + billboards, depth-tested. When post-processing is on this
        //     renders into an HDR target and is then bloomed/tonemapped onto the window; the UI
        //     passes below stay in display space, so a HUD is never graded along with the world.
        _ctx.Enable(EnableCap.DepthTest);
        _ctx.DepthFunc(DepthFunction.Lequal);
        AllocPhase(null);   // [wyrdmark-perf-render] BDV_ALLOC_PHASES
        if (_world.Environment.Pipeline.Enabled)   // [pipeline] the frame graph (Graphics/Pipeline, docs/native/pipeline.md)
            (_pipeline ??= new FramePipeline()).Render(_meshRenderer, _world.Scene, cam, _world.Environment, size.X, size.Y, fb.X, fb.Y);
        else
        {
            bool hdr = _postFx.Begin(_world.Environment, fb.X, fb.Y);
            _meshRenderer.Render(_world.Scene, cam, _world.Environment, size.X, size.Y);
            if (hdr)
            {
                _postFx.SceneProjection = proj;
                _postFx.SceneView = cam.ViewMatrix;
                _postFx.End(_world.Environment, fb.X, fb.Y);
            }
        }

        AllocPhase("alloc.world");
        // (2) Immediate-mode pass in the camera's projection — SpriteBatcher manages its own depth.
        _ctx.Disable(EnableCap.DepthTest);
        _ctx.Disable(EnableCap.CullFace);
        Draw.Projection = proj;
        _defaultShader.Use();
        _defaultShader.SetUniform("u_proj", proj);
        _game.Render(_defaultShader);
        SpriteBatcher.Flush();
        Draw.Flush(_defaultShader);

        // (3) Screen-space overlay (always screen ortho) for HUD / UI.
        Draw.Projection = Matrix4x4.CreateOrthographicOffCenter(0, size.X, size.Y, 0, -100f, 100f);
        AllocPhase("alloc.immediate");
        if (hud)
            _game.OnHud();
        if (hud)
            RaiseHud();   // [wyrdmark-ui] screen-space overlays of modules (Engine.Hud)
        SpriteBatcher.Flush();
        Draw.Flush(_defaultShader);            // lines/shapes drawn in OnHud, in the screen projection, this frame
        AllocPhase("alloc.hud");
    }

    // [wyrdmark-perf-render] BDV_ALLOC_PHASES=1 with --bench: the main thread's allocations per render phase (KB / frame, as bench
    // sections "alloc.<phase>"), to find what allocates after the game's frame end. AllocPhase(null) starts a stretch.
    internal static readonly bool AllocPhases = Environment.GetEnvironmentVariable("BDV_ALLOC_PHASES") == "1";
    private long _allocMark;
    internal void AllocPhase(string? phase)
    {
        if (!AllocPhases || !Benchmarking)
            return;
        long a = GC.GetAllocatedBytesForCurrentThread();
        if (phase != null)
            BenchSections[phase] = (BenchSections.TryGetValue(phase, out var v) ? v : 0) + (a - _allocMark) / 1024.0;
        _allocMark = a;
    }
    /// <summary>[wyrdmark-perf-render] A finer probe inside a phase (its own mark): <c>AllocProbe(null)</c> starts, a name ends a stretch.</summary>
    internal static void AllocProbe(string? phase)
    {
        if (!AllocPhases || !Benchmarking)
            return;
        long a = GC.GetAllocatedBytesForCurrentThread();
        if (phase != null)
            BenchSections[phase] = (BenchSections.TryGetValue(phase, out var v) ? v : 0) + (a - _probeMark) / 1024.0;
        _probeMark = a;
    }
    private static long _probeMark;

    /// <summary>When set, a <c>--shot</c> capture is taken at the first frame end where this returns true (instead of after
    /// <c>--frames</c> frames): a harness that knows when the page has reached its state (BdvEngine.Web.WebHarness).</summary>
    public static Func<bool>? CaptureGate;

    /// <summary>End of frame: capture requests, the offscreen preview, counters.</summary>
    private void FinishFrame(Vector2D<int> fb)
    {
        if (_offscreen)
            _gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        _gl.Viewport(0, 0, (uint)fb.X, (uint)fb.Y);

        if (Screenshot.PendingPath != null)
        {
            Screenshot.CaptureFullPpm(Screenshot.PendingPath);
            Console.WriteLine($"Saved {Screenshot.PendingPath}");
            Screenshot.PendingPath = null;
        }
        if (Volatile.Read(ref BdvEngine.Dev.FrameCapture.Pending) != 0)
        {
            _capFb = fb;
            BdvEngine.Dev.FrameCapture.EndOfFrame(_readFrameGl ??= ReadFrameGl);
        }   // [console] Shot()

        // Headless preview: render a few frames, save a PNG, and close.
        if (_config.CapturePath != null && (CaptureGate != null ? CaptureGate() : ++_captureFrame >= _config.CaptureFrame))
        {
            Screenshot.CapturePng(_config.CapturePath);
            Console.WriteLine($"[capture] saved {_config.CapturePath} ({fb.X}x{fb.Y})");
            Console.WriteLine($"[shaders] gl programs={GlShaderStats.Programs} link_ms={GlShaderStats.Milliseconds:F0} | {SurfaceFrame.Summary()}");   // [integration]
            SamplerBudget.PrintReport();
            _window.Close();
        }
        // An offscreen capture is drawn into a corner of the window (or into an FBO): show the whole picture
        // scaled to fit the visible window instead, so a capture window doesn't look like a cropped game.
        if (_offscreen && !_hosted && !Benchmarking && !Hidden)
            PresentOffscreenPreview();   // the live host letterboxes itself

        CurrentDrawCalls = GLStats.DrawCalls;
        if (Benchmarking)
            BenchRenderEnd();
        else if (PresentCaptureNow)
            CapturePresentGl();   // [webgpu] --present-capture (the swap follows this frame)
    }

    // [console] FrameCapture (EvalApi.Shot): the frame just drawn, bottom-up RGBA, read on the main thread
    private Vector2D<int> _capFb;
    private Func<(byte[], int, int)>? _readFrameGl;
    private unsafe (byte[], int, int) ReadFrameGl()
    {
        int w = _capFb.X, h = _capFb.Y;
        if (w <= 0 || h <= 0)
            return (Array.Empty<byte>(), 0, 0);
        var buf = new byte[w * h * 4];
        _gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, Gfx.DefaultFramebuffer);
        _gl.PixelStore(PixelStoreParameter.PackAlignment, 4);
        fixed (byte* p = buf)
            _gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        _gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        return (buf, w, h);
    }

    private uint _previewFbo, _previewColor;
    private int _previewW, _previewH;

    /// <summary>Letterbox the offscreen image over the whole visible window (after any capture has read it).</summary>
    private void PresentOffscreenPreview()
    {
        var win = _window.FramebufferSize;
        if (win.X <= 0 || win.Y <= 0 || _offFbW <= 0 || _offFbH <= 0)
            return;
        var gl = _gl;
        const Silk.NET.OpenGL.FramebufferTarget Read = Silk.NET.OpenGL.FramebufferTarget.ReadFramebuffer, DrawT = Silk.NET.OpenGL.FramebufferTarget.DrawFramebuffer;
        gl.Disable(EnableCap.ScissorTest);
        uint src = Gfx.DefaultFramebuffer;
        if (src == 0)
        {
            // The image sits in the lower-left of the window's own framebuffer and a blit can't overlap itself: copy it out.
            if (_previewFbo == 0 || _previewW != _offFbW || _previewH != _offFbH)
            {
                if (_previewFbo != 0)
                {
                    gl.DeleteFramebuffer(_previewFbo);
                    gl.DeleteRenderbuffer(_previewColor);
                }
                _previewW = _offFbW;
                _previewH = _offFbH;
                _previewFbo = gl.GenFramebuffer();
                gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, _previewFbo);
                _previewColor = gl.GenRenderbuffer();
                gl.BindRenderbuffer(Silk.NET.OpenGL.RenderbufferTarget.Renderbuffer, _previewColor);
                gl.RenderbufferStorage(Silk.NET.OpenGL.RenderbufferTarget.Renderbuffer, Silk.NET.OpenGL.InternalFormat.Rgba8, (uint)_previewW, (uint)_previewH);
                gl.FramebufferRenderbuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, Silk.NET.OpenGL.FramebufferAttachment.ColorAttachment0,
                    Silk.NET.OpenGL.RenderbufferTarget.Renderbuffer, _previewColor);
            }
            gl.BindFramebuffer(Read, 0);
            gl.BindFramebuffer(DrawT, _previewFbo);
            gl.BlitFramebuffer(0, 0, _offFbW, _offFbH, 0, 0, _offFbW, _offFbH, ClearBufferMask.ColorBufferBit, Silk.NET.OpenGL.BlitFramebufferFilter.Nearest);
            src = _previewFbo;
        }
        float k = MathF.Min(win.X / (float)_offFbW, win.Y / (float)_offFbH);
        int dw = (int)(_offFbW * k), dh = (int)(_offFbH * k), dx = (win.X - dw) / 2, dy = (win.Y - dh) / 2;
        gl.BindFramebuffer(DrawT, 0);
        gl.Viewport(0, 0, (uint)win.X, (uint)win.Y);
        gl.ClearColor(0f, 0f, 0f, 1f);
        gl.Clear(ClearBufferMask.ColorBufferBit);
        gl.BindFramebuffer(Read, src);
        gl.BlitFramebuffer(0, 0, _offFbW, _offFbH, dx, dy, dx + dw, dy + dh, ClearBufferMask.ColorBufferBit, Silk.NET.OpenGL.BlitFramebufferFilter.Linear);
        gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
    }

    // ── offscreen target ──────────────────────────────────────────────────────

    private bool _offDecided, _offscreen;
    private int _offW, _offH, _offFbW, _offFbH;
    private uint _offFbo, _offColor, _offDepth;

    /// <summary>Decide (once, on the first rendered frame, when the OS has settled the window size)
    /// whether to render offscreen, and set the target up.</summary>
    private void DecideOffscreen()
    {
        _offDecided = true;
        var argv = BdvEngine.Dev.LiveHosting.CommandLineArgs();
        var want = _config.Size;
        var got = _window.Size;
        _offscreen = WillRenderOffscreen(argv);
        if (!_offscreen)
            return;
        float dpr = OffscreenPixelRatio(argv);
        _offW = want.X;
        _offH = want.Y;
        _offFbW = Math.Max(1, (int)MathF.Round(want.X * dpr));
        _offFbH = Math.Max(1, (int)MathF.Round(want.Y * dpr));
        var fb0 = _window.FramebufferSize;
        if (!_hosted && fb0.X >= _offFbW && fb0.Y >= _offFbH && !Benchmarking && !Hidden)   // (an invisible window's own buffer: not reliable)
        {
            // The window's own framebuffer has room (a retina backing store): render into its lower-left
            // _offFbW×_offFbH region. Everything that "returns to the screen" (post-fx composites bind 0)
            // lands in the image too.
            Gfx.DefaultFramebuffer = 0;
        }
        else
        {
            // A real FBO. Passes that bind framebuffer 0 directly instead of Gfx.DefaultFramebuffer
            // (post-processing) will miss it at this size.
            var gl = _gl;
            _offFbo = gl.GenFramebuffer();
            gl.BindFramebuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, _offFbo);
            _offColor = gl.GenRenderbuffer();
            gl.BindRenderbuffer(Silk.NET.OpenGL.RenderbufferTarget.Renderbuffer, _offColor);
            gl.RenderbufferStorage(Silk.NET.OpenGL.RenderbufferTarget.Renderbuffer, Silk.NET.OpenGL.InternalFormat.Rgba8, (uint)_offFbW, (uint)_offFbH);
            gl.FramebufferRenderbuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, Silk.NET.OpenGL.FramebufferAttachment.ColorAttachment0,
                Silk.NET.OpenGL.RenderbufferTarget.Renderbuffer, _offColor);
            _offDepth = gl.GenRenderbuffer();
            gl.BindRenderbuffer(Silk.NET.OpenGL.RenderbufferTarget.Renderbuffer, _offDepth);
            gl.RenderbufferStorage(Silk.NET.OpenGL.RenderbufferTarget.Renderbuffer, Silk.NET.OpenGL.InternalFormat.Depth24Stencil8, (uint)_offFbW, (uint)_offFbH);
            gl.FramebufferRenderbuffer(Silk.NET.OpenGL.FramebufferTarget.Framebuffer, Silk.NET.OpenGL.FramebufferAttachment.DepthStencilAttachment,
                Silk.NET.OpenGL.RenderbufferTarget.Renderbuffer, _offDepth);
            var status = gl.CheckFramebufferStatus(Silk.NET.OpenGL.FramebufferTarget.Framebuffer);
            if (status != Silk.NET.OpenGL.GLEnum.FramebufferComplete)
                Console.Error.WriteLine($"[offscreen] framebuffer incomplete: {status}");
            Gfx.DefaultFramebuffer = _offFbo;
        }
        Console.WriteLine($"[offscreen] rendering {_offW}x{_offH} (x{dpr:0.##} = {_offFbW}x{_offFbH} px) " +
                          $"{(_offFbo != 0 ? "into an FBO" : "in the window's framebuffer")} — the window is {got.X}x{got.Y}");
        _game.OnResize();
    }

    /// <summary>Will the frames render offscreen at exactly <see cref="EngineConfig.Size"/>? The live host, <c>--offscreen</c>,
    /// <c>--bench</c> and <c>BDV_OFFSCREEN</c> force it; otherwise a capture bigger than the window does.</summary>
    private bool WillRenderOffscreen(string[] argv)
    {
        bool? forced = _hosted ? true : _config.Offscreen;   // live host: always a target of exactly the requested size
        if (forced == null && (argv.Contains("--offscreen") || Benchmarking))
            forced = true;
        if (forced == null && Environment.GetEnvironmentVariable("BDV_OFFSCREEN") is { } eo)
            forced = eo is "1" or "true";
        var want = _config.Size;
        var got = _window.Size;
        // a hidden window is never fitted to the screen by the OS: decide as for the visible window it stands for (the screen,
        // less the menu bar, must hold the window and its title bar)
        if (Hidden && forced == null && _config.CapturePath != null && _window.Monitor is { } mon)
        {
            try
            {
                var b = mon.Bounds.Size;
                if (b.X > 0 && b.Y > 0)
                    got = new Vector2D<int>(Math.Min(got.X, b.X), Math.Min(got.Y, b.Y - 25 - 28));
            }
            catch { }
        }
        bool off = forced ?? (_config.CapturePath != null && (got.X < want.X || got.Y < want.Y));
        // --hidden: an invisible window's own framebuffer is not something to render into or read back from — render what the
        // window would show into a target of the window's size and pixel ratio instead (OffscreenPixelRatio)
        _hiddenOffscreen = !off && Hidden;
        return off || Hidden;
    }

    /// <summary>The frames render offscreen only because the window is hidden (<see cref="Hidden"/>): at the window's own pixel
    /// ratio, so the pictures are those the visible window would show.</summary>
    private bool _hiddenOffscreen;

    /// <summary>The offscreen target's pixel ratio: <see cref="EngineConfig.PixelRatio"/>, <c>--dpr</c>, <c>BDV_DPR</c>, the
    /// live host's, else 1.</summary>
    private float OffscreenPixelRatio(string[] argv)
    {
        float dpr = _config.PixelRatio;
        int di = Array.IndexOf(argv, "--dpr");
        if (dpr <= 0 && di >= 0 && di + 1 < argv.Length && float.TryParse(argv[di + 1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var argDpr))
            dpr = argDpr;
        if (dpr <= 0 && float.TryParse(Environment.GetEnvironmentVariable("BDV_DPR"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var envDpr))
            dpr = envDpr;
        if (dpr <= 0 && _hiddenOffscreen && _window != null && _window.Size.X > 0 && _window.FramebufferSize.X > 0)
            dpr = _window.FramebufferSize.X / (float)_window.Size.X;   // the hidden window's backing scale (Retina: 2)
        if (dpr <= 0)
            dpr = _hosted ? _hostDpr : 1;
        return dpr;
    }

    /// <summary>Before the game's Init: the pixel ratio its frames will have (<see cref="Gfx.StartPixelRatio"/>), so code that
    /// runs at start-up sees it — a web page's module script reads <c>window.devicePixelRatio</c> once to size its canvas and
    /// render targets (a browser knows it from the first script on). The sizes themselves are set by the first frame.</summary>
    private void PublishStartPixelRatio()
    {
        var argv = BdvEngine.Dev.LiveHosting.CommandLineArgs();
        if (WillRenderOffscreen(argv))
        {
            Gfx.StartPixelRatio = OffscreenPixelRatio(argv);
            return;
        }
        var size = _window.Size;
        var fb = _window.FramebufferSize;
        Gfx.StartPixelRatio = size.X > 0 && fb.X > 0 ? fb.X / (float)size.X : 1f;
    }

    private void DrawStatsOverlay(int viewportW, int viewportH, bool editorOpen)
    {
        // The editor's Inspector owns the top-right corner; drop the stats to the bottom-left
        // while it's open so the two don't stack.
        var pos = editorOpen ? new Vector2(8, viewportH - 64) : new Vector2(viewportW - 220 - 8, 8);
        ImGui.SetNextWindowPos(pos, ImGuiCond.Always);
        var flags = ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoTitleBar
                  | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                  | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav
                  | ImGuiWindowFlags.AlwaysAutoResize;
        ImGui.Begin("##unified_stats", flags);
        var color = CurrentFps >= 55 ? new Vector4(0.3f, 1f, 0.3f, 1f)
                  : CurrentFps >= 30 ? new Vector4(1f, 0.85f, 0.3f, 1f)
                                     : new Vector4(1f, 0.4f, 0.4f, 1f);
        ImGui.TextColored(color, $"{CurrentFps} FPS");
        ImGui.Text($"{CurrentDrawCalls} draw calls");
        var wp = ImGui.GetWindowPos(); var ws = ImGui.GetWindowSize(); StatsBox = new Vector4(wp.X, wp.Y, ws.X, ws.Y);
        ImGui.End();
    }

    /// <summary>[malleus-topstrip] Where the engine's stats box was last drawn (x, y, w, h in window points; all zero when the
    /// stats are off), so a game's HUD can keep its own corner readouts and trackers clear of it.</summary>
    public static Vector4 StatsBox { get; private set; }

    private void OnClosing()
    {
        _shutDown = true;   // [wyrdmark-lead] nothing later in this frame touches the GPU
        EditorShutdown();   // [editor] persist layout / editor state
        _game.OnShutdown();
        WebHooks.CloseWebViews?.Invoke();   // [web-view] native web views close with the window (their sound stops)
        WebHooks.TerminateJsWorkers?.Invoke();   // worker threads end with the game (a hosted run then unloads)
        AudioManager.Shutdown();
        _imgui?.Dispose();
        _pipeline?.Dispose();
        _pipeline = null;   // [pipeline]
        _meshRenderer?.Dispose();
        _postFx?.Dispose();
        _defaultShader?.Dispose();
        InputManager.Shutdown();
        _input.Dispose();
        _gl.Dispose();
    }
}

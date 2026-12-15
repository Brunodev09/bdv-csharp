using System.Diagnostics;
using System.Numerics;
using ImGuiNET;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;
using BdvEngine.Rhi;
using BdvEngine.Rhi.WebGpu;

namespace BdvEngine;

// [webgpu] The engine on the native WebGPU backend — [wave 4] the default (GraphicsBackend.Auto: WebGPU, else OpenGL with one
// line), or EngineConfig.GraphicsBackend = WebGpu / --webgpu / BDV_BACKEND=webgpu (explicit: no fallback).
// Window without a GL context + a wgpu surface; the game ticks exactly as on GL (OnUpdate is shared).
// Phase B: the frame is drawn by the engine's NORMAL render path — RenderWorld → MeshRenderer / PostProcess / Snapshot … —
// through Gfx.Ctx, a GL-shaped context that runs on the RHI (RhiGl: textures, buffers, vertex arrays, framebuffers, state,
// passes); Shaders are translated GLSL programs. Then RhiImGui, into an offscreen GL-oriented back buffer that is presented
// to the surface (and read back for --shot). Textures, meshes and render targets are native GpuTextures / GpuBuffers.
// [wave 4] No GL context exists on WebGPU (Gfx.Gl is null): every subsystem is ported. BDV_WEBGPU_RENDERER=phasea draws with
// phase A's RhiSceneRenderer instead (that A/B path still makes a hidden GL context for its resources). docs/WEBGPU.md.
public sealed partial class Engine
{
    private IWindow? _glHost;
    private WgpuDevice? _wgpu;
    private RhiSceneRenderer? _rhiScene;   // phase A's renderer (BDV_WEBGPU_RENDERER=phasea)
    private RhiGl? _rhiGl;
    private RhiImGui? _rhiImgui;
    private GpuPresenter? _presenter;
    private GpuTexture? _bbColor, _bbDepth;
    private double _rhiCpuMs, _rhiCpuAvg;
    private long _rhiFrameDraws, _rhiFrameRanges, _rhiFrameMulti, _rhiFrameSubmits;   // [wave 2] last frame, see OnRenderWebGpu
    private (long d, long r, long m, long s) _rhiMark;
    private int _updateDraws, _renderEndDraws;   // [wave 2] engine draws issued during update (counted in [capture] draws=)

    /// <summary>The backend this engine renders with.</summary>
    public Rhi.GraphicsBackend Backend => _config.GraphicsBackend;

    /// <summary>The WebGPU device when running on the WebGPU backend (null on GL).</summary>
    public GpuDevice? Gpu => _wgpu;

    /// <summary>[wave 4] The backend when nothing selects one (no <c>--gl</c> / <c>--webgpu</c>, no <c>BDV_BACKEND</c>, no
    /// <see cref="EngineConfig.GraphicsBackend"/> set in code): <see cref="Rhi.GraphicsBackend.Auto"/> — WebGPU, or OpenGL
    /// with one "[webgpu] unavailable (…)" line when WebGPU can't start here (silently where no wgpu-native binary exists).
    /// docs/WEBGPU.md §14.</summary>
    public const Rhi.GraphicsBackend DefaultBackend = Rhi.GraphicsBackend.Auto;

    internal static Rhi.GraphicsBackend BackendFromEnvironment()
    {
        var argv = BdvEngine.Dev.LiveHosting.CommandLineArgs();   // [wave 3] under the live host: the run's arguments
        if (argv.Contains("--webgpu"))
            return Rhi.GraphicsBackend.WebGpu;
        if (argv.Contains("--gl"))
            return Rhi.GraphicsBackend.Gl;
        return Environment.GetEnvironmentVariable("BDV_BACKEND")?.Trim().ToLowerInvariant() switch
        {
            "webgpu" or "wgpu" => Rhi.GraphicsBackend.WebGpu,
            "gl" or "opengl" => Rhi.GraphicsBackend.Gl,
            "auto" => Rhi.GraphicsBackend.Auto,
            _ => DefaultBackend,
        };
    }

    /// <summary>BDV_WEBGPU_RENDERER=phasea: phase A's standalone RhiSceneRenderer instead of the engine's path (A/B only).</summary>
    private static bool PhaseARenderer => Environment.GetEnvironmentVariable("BDV_WEBGPU_RENDERER") is { } r && r.Equals("phasea", StringComparison.OrdinalIgnoreCase);

    private bool _webGpuFellBack;   // [wave 4] an automatic start whose window surface failed: Run continues on GL
    private double _wgpuStartMs;     // [wave 4] library + device + probe surface, before the window
    private bool _autoBackend;       // [wave 4] the backend was Auto (WebGPU failures fall back instead of throwing)

    /// <summary>[wave 4] Decide the backend before any window exists. GL: nothing to do. WebGPU / Auto: create the device
    /// through <see cref="Rhi.WebGpu.WebGpuProbe"/> (library, adapter, limits, device and, for a window, a test surface). On
    /// an automatic start a failure prints one line and returns false (run on GL); an explicit WebGPU start throws. On
    /// return <see cref="EngineConfig.GraphicsBackend"/> holds the backend that will run.</summary>
    private bool StartWebGpu(bool hosted)
    {
        var want = _config.GraphicsBackend;
        if (want == Rhi.GraphicsBackend.Gl)
            return false;   // --gl / BDV_BACKEND=gl / code: no probe at all
        _autoBackend = want == Rhi.GraphicsBackend.Auto;
        Rhi.WebGpu.WebGpuProbe.Quiet = _autoBackend;
        try
        {
            long t0 = Stopwatch.GetTimestamp();
            _wgpu = Rhi.WebGpu.WebGpuProbe.CreateDevice(probeSurface: !hosted);
            _wgpuStartMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (hosted)
                _wgpu.TrackObjects = true;   // [wave 4] a hot reload releases everything the run made (RunHostedWebGpu)
            _config.GraphicsBackend = Rhi.GraphicsBackend.WebGpu;
            return true;
        }
        catch (Rhi.WebGpu.WebGpuUnavailableException e) when (_autoBackend)
        {
            _config.GraphicsBackend = Rhi.GraphicsBackend.Gl;
            if (!e.Silent)
                ReportWebGpuUnavailable(e);
            return false;
        }
        finally { Rhi.WebGpu.WebGpuProbe.Quiet = false; }
    }

    /// <summary>The one line an automatic start prints when it takes OpenGL.</summary>
    private static void ReportWebGpuUnavailable(Rhi.WebGpu.WebGpuUnavailableException e)
        => Console.WriteLine($"[webgpu] unavailable ({e.Stage}: {e.Reason}): running on OpenGL");

    private void RunWebGpu()
    {
        var options = WindowOptions.Default;
        options.Title = _config.Title + " [WebGPU]";
        options.Size = _config.Size;
        options.API = GraphicsAPI.None;
        options.VSync = _config.VSync;
        options.FramesPerSecond = 0;
        options.UpdatesPerSecond = 0;
        options.ShouldSwapAutomatically = false;
        if (Benchmarking)
            options.IsVisible = false;
        if (Hidden)
            options.IsVisible = false;   // --hidden / BDV_HIDDEN=1 (Dock: OnLoadWebGpu)
        _window = Window.Create(options);
        _window.Load += OnLoadWebGpu;
        _window.Update += OnUpdate;
        _window.Render += OnRenderWebGpu;
        _window.Resize += _ => _game.OnResize();
        _window.FramebufferResize += s => { if (!_offscreen) _wgpu?.Surface?.Configure(s.X, s.Y, _config.VSync); };
        _window.Closing += OnClosingWebGpu;
        _window.Run();
        if (_webGpuFellBack)
        {
            try
            {
                _window.Dispose();
            }
            catch { /* already gone */ }
        }   // [wave 4] Run continues on GL
    }

    private void OnLoadWebGpu()
    {
        _shutDown = false;   // [wyrdmark-lead] a window that opens again (a hosted re-run) runs its frames
        if (Hidden && !_hosted)
            HideFromDock();   // (after the windowing library made this a regular app)
        ReadDisplayRefresh();
        if (!_hosted)
        {
            // [wave 4] the window's surface first, before anything else is created: if it fails on an automatic start, the
            // window closes with nothing initialised and Run takes the GL path (the probe already made a test surface, so
            // this is rare: BDV_WEBGPU_FORCE_FAIL=window exercises it)
            try
            {
                _wgpu!.AttachSurface(_window);
                if (_presentCapturePath != null && !_wgpu.Surface!.EnableCapture())
                    Console.WriteLine("[present-capture] unavailable: the surface can't be read back");
                var wfb = _window.FramebufferSize;
                _wgpu.Surface!.Configure(wfb.X, wfb.Y, _config.VSync && !Benchmarking);
            }
            catch (Rhi.WebGpu.WebGpuUnavailableException e) when (_autoBackend)
            {
                ReportWebGpuUnavailable(e);
                _webGpuFellBack = true;
                _config.GraphicsBackend = Rhi.GraphicsBackend.Gl;
                _wgpu?.Dispose();
                _wgpu = null;
                _window.Close();
                return;
            }
        }
        // [wave 4] No GL context on WebGPU: every subsystem renders through Gfx.Ctx (the RHI), so the hidden 16×16 GL "resource
        // host" waves 1–3 kept for unported code is gone (Gfx.Gl is null; Gfx.HasGpu says whether a GPU context exists).
        // Only phase A's standalone renderer (BDV_WEBGPU_RENDERER=phasea) still builds engine resources through GL: it keeps one.
        bool phaseA = PhaseARenderer;
        if (phaseA && _hosted)
        {
            _window.GLContext?.MakeCurrent();   // the hosted run's hidden window has a GL context in phase A mode only
            _gl = GL.GetApi(_window);
        }
        else if (phaseA)
        {
            var go = WindowOptions.Default;
            go.IsVisible = false;
            go.Size = new Vector2D<int>(16, 16);
            go.API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(4, 1));
            go.ShouldSwapAutomatically = false;
            _glHost = Window.Create(go);
            _glHost.Initialize();
            _glHost.MakeCurrent();
            _gl = GL.GetApi(_glHost);
        }
        else
            _gl = null!;
        Gfx.Gl = _gl;

        Rhi.Shaders.GlslProgramCache.Prewarm();   // translator fingerprint for the on-disk shader cache, off the main thread
        // [wave 4] the device was made before the window (StartWebGpu → WebGpuProbe); a windowed run attached its surface above
        string glNote = _gl != null ? $"; GL host (phase A): {_gl.GetStringS(StringName.Renderer)}" : "";
        if (_hosted)
            // [wave 3] headless device: the live host shows the frame in its own window ([wave 4] through its IOSurface)
            Console.WriteLine($"[webgpu] {_wgpu!.Caps.Backend} on {_wgpu.Caps.Adapter}; hosted (headless device, presented by the host){glNote}; device {_wgpuStartMs:0} ms");
        else
        {
            var fb = _window.FramebufferSize;
            Console.WriteLine($"[webgpu] {_wgpu!.Caps.Backend} on {_wgpu.Caps.Adapter}; surface {fb.X}x{fb.Y} {_wgpu.Surface!.Format}{glNote}; device + probe {_wgpuStartMs:0} ms");
        }
        if (!phaseA)
        {
            // the engine's GL-shaped context on the RHI: from here on, Texture / Mesh / Shader / Framebuffer … are WebGPU objects
            _rhiGl = new RhiGl(_wgpu);
            Rhi.Shaders.PipelinePrecache.Start(_wgpu);   // [malleus-perf] last run's programs + pipelines, on a background thread
            if (_config.ShowStats)
                _rhiGl.FrameTiming = true;   // [wave 3] GPU time line in the stats box (also BDV_WEBGPU_GPUTIME=1)
            Gfx.Ctx = new GfxContext(_rhiGl);
            _ctx = Gfx.Ctx;
        }

        _input = _hostInput ?? _window.CreateInput();
        InputManager.Initialize(_input);
        InputManager.AttachWindow(_inputView ?? _window);   // [focus] window blur / focus for the DOM
        AssetManager.Init();
        AudioManager.Init();
        Registrations.RegisterDefaults();

        if (!_hosted)
            _presenter = new GpuPresenter(_wgpu);
        // [wave 3 editor] ImGui on the RHI with the editor's io config / fonts (Silk's onConfigureIO on GL); image IDs are
        // RhiGl texture names
        _rhiImgui = new RhiImGui(_wgpu, _input, EditorConfigureImGui, new Vector2(_config.Size.X, _config.Size.Y));
        if (_rhiGl != null)
            _rhiImgui.ResolveTexture = (IntPtr id, out GpuTextureView? view, out GpuSampler? sampler) =>
                BdvEngine.Dev.Rewind.ResolveImGuiTexture(id, out view, out sampler) || _rhiGl.ResolveImGuiTexture(id, out view, out sampler);   // [rewind] the held paused frame
        if (phaseA)
            _rhiScene = new RhiSceneRenderer(_wgpu);
        else
        {
            _ctx.Enable(EnableCap.Blend);
            _ctx.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
            _ctx.Enable(EnableCap.CullFace);
            _ctx.CullFace(TriangleFace.Back);
            _meshRenderer = new MeshRenderer();
            _postFx = new PostProcess();
            _defaultShader = new DefaultShader();
        }
        UI.ApplyDefaultStyle();
        if (!phaseA)
            EditorLoad();   // [wave 3 editor] the docked editor (F1 / --editor / tools/bdv-editor), as on GL

        _game.World = _world;
        PublishStartPixelRatio();
        // [editor-save] the project's saved inspector edits (editor/overrides.json)
        EditorHooks.InitOverrides?.Invoke(SketchFile);
        _game.Init();
        _world.Scene.Load();
    }

    private void EnsureBackBuffer(int w, int h)
    {
        if (_bbColor != null && _bbColor.Width == w && _bbColor.Height == h)
            return;
        if (_bbColor != null)
        {
            _presenter?.Forget(_bbColor.View);
            _bbColor.Dispose();
            _bbDepth!.Dispose();
        }   // (no presenter under the live host)
        _bbColor = _wgpu!.CreateTexture(TextureDesc.D2(w, h, GpuFormat.Rgba8Unorm, TextureUsage.RenderTarget | TextureUsage.Sampled | TextureUsage.CopySrc, label: "engine.backbuffer"));
        _bbDepth = _wgpu.CreateTexture(TextureDesc.D2(w, h, GpuFormat.Depth24Plus, TextureUsage.RenderTarget, label: "engine.depth"));
    }

    /// <summary>[wyrdmark-perf-render] Frames submitted ahead of the GPU at a frame end (EndFrame's bound: with 1 the CPU records the
    /// next frame while the GPU runs this one). Every frame in flight keeps its command buffers alive — wgpu-native gives each pass
    /// two Metal command buffers — and Metal keeps their storage in a pool sized by the most ever alive: 2 → 1 frames cut WYRDMARK's
    /// hut route from 525 to 353 MB of IOAccelerator memory at the same frame interval (GPU-bound routes: the GPU never waits;
    /// docs/native/perfrender.md). <c>BDV_FRAMES_IN_FLIGHT</c> (1–3, default 1; was 2), bench toggle <c>inflight</c>.</summary>
    internal static readonly int FramesInFlightDefault = int.TryParse(Environment.GetEnvironmentVariable("BDV_FRAMES_IN_FLIGHT"), out var fif) ? Math.Clamp(fif, 1, 3) : 1;
    internal static int FramesInFlight = FramesInFlightDefault;   // (after the default: static initializers run in order)

    private void OnRenderWebGpu(double delta)
    {
        FrameLog.Mark(FrameLog.P.RenStart);
        _renderStartStatic = Stopwatch.GetTimestamp();
        try
        {
            OnRenderWebGpuCore(delta);
        }
        finally { FrameLog.Mark(FrameLog.P.End); }
    }

    private void OnRenderWebGpuCore(double delta)
    {
        if (_wgpu == null)
            return;
        if (Benchmarking)
            BenchRenderStart();
        if (_hosted)
            _window.GLContext?.MakeCurrent();
        else
            _glHost?.MakeCurrent();
        Gfx.Ctx?.DrainDeferredDeletes();   // [malleus-glue2] GPU objects released from worker threads (GfxContext)
        double cpu0 = ThreadCpu.Seconds();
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

        if (_presentCapturePending)
        {
            RetryPresentCapture();
            return;
        }   // [wave 2] the frame waiting for a surface image
        if (!_offDecided)
            DecideOffscreenWebGpu();
        var size = _offscreen ? new Vector2D<int>(_offW, _offH) : _window.Size;
        var fb = _offscreen ? new Vector2D<int>(_offFbW, _offFbH) : _window.FramebufferSize;
        if (fb.X <= 0 || fb.Y <= 0)
            return;
        Gfx.IsOffscreen = _offscreen;
        Gfx.WindowWidth = size.X;
        Gfx.WindowHeight = size.Y;
        Gfx.FramebufferWidth = fb.X;
        Gfx.FramebufferHeight = fb.Y;
        EnsureBackBuffer(fb.X, fb.Y);

        if (_rhiScene != null)
        {
            _world.Scene.RebakeMatrices();
            var enc = _wgpu.CreateCommandEncoder("frame");
            _rhiScene.Render(enc, _world.Scene, _world.Camera, _world.Environment, _bbColor!, _bbDepth!, size.X, size.Y);
            CurrentDrawCalls = _rhiScene.DrawCalls;
            _rhiImgui!.NewFrame((float)delta, size.X, size.Y, fb.X / (float)size.X);
            if (_config.ShowStats)
                DrawWebGpuStats(size.X);
            var io0 = ImGui.GetIO();
            InputManager.UiWantsMouse = io0.WantCaptureMouse;
            InputManager.UiWantsKeyboard = io0.WantCaptureKeyboard;
            _rhiImgui.Render(enc, _bbColor!);
            _wgpu.Submit(enc.Finish());
        }
        else
        {
            // the engine's own frame, exactly as on GL (RenderWorld: clear, scene + post-fx, 2D / HUD passes)
            // [wave 2] draws issued since the last frame's render ended (update: a web page's / ThreeApp's renderer.render)
            _updateDraws = Math.Max(0, GLStats.DrawCalls - _renderEndDraws);
            GLStats.Reset();
            _rhiGl!.SetDefaultFramebuffer(_bbColor!, _bbDepth!);
            Gfx.DefaultFramebuffer = 0;   // RhiGl's name 0 = this back buffer (the editor points it at its viewport while it draws the game)
            _ctx.BindFramebuffer(FramebufferTarget.Framebuffer, 0);
            if (EditorRender(delta, size, fb))   // [wave 3 editor] game → the Viewport panel's texture, then the editor UI (RhiImGui)
            {
                CurrentDrawCalls = GLStats.DrawCalls;
                _renderEndDraws = GLStats.DrawCalls;
            }
            else
            {
                bool gpuT = BdvEngine.Graphics.GpuPassTimes.Begin();
                if (RenderAB.Due)
                    RenderWorldAB(size, fb);   // [malleus-perf2] BDV_AB (its closures live in that method: no per-frame allocation)
                else
                    RenderWorld(_world.Camera, size, fb, hud: true);
                if (gpuT)
                    BdvEngine.Graphics.GpuPassTimes.End("engine frame: the screen render (scene / composer output, post, HUD)");
                BdvEngine.Graphics.GpuPassTimes.FrameEnd();
                CurrentDrawCalls = GLStats.DrawCalls;
                _renderEndDraws = GLStats.DrawCalls;

                AllocPhase(null);   // [wyrdmark-perf-render]
                _rhiImgui!.NewFrame((float)delta, size.X, size.Y, fb.X / (float)size.X);
                var io = ImGui.GetIO();
                UI.Render(size.X, size.Y);
                _editorPlugin?.DrawSceneEditor(_world, size.X, size.Y);
                InputManager.UiWantsMouse = io.WantCaptureMouse || (_editorPlugin?.IsManipulating ?? false) || BdvEngine.Gui.Root.AnyWantsPointer;
                BdvEngine.Gui.Root.AnyWantsPointer = false;
                InputManager.UiWantsKeyboard = io.WantCaptureKeyboard || BdvEngine.Gui.Root.AnyWantsKeyboard;
                BdvEngine.Gui.Root.AnyWantsKeyboard = false;
                if (_config.ShowStats)
                    DrawWebGpuStats(size.X);
                if (_hosted)
                    DrawLiveOverlay(size.X, size.Y);   // live host: compile errors over the last good build
                if (BdvEngine.Dev.DevConsole.Enabled)
                    BdvEngine.Dev.DevConsole.DrawOverlay(size.X, size.Y);   // F12 overlay console (TS run-time console)
                BdvEngine.Dev.Rewind.DrawOverlay(size.X, size.Y);   // [rewind] BDV_REWIND: the paused banner and the comment pins
                _rhiImgui.Render(_rhiGl.Encoder, _bbColor!);
                EditorAfterImGui();   // [editor] font atlas changes happen between frames
                AllocPhase("alloc.imgui");   // [wyrdmark-perf-render]
            }
            // [wave 2] what the whole frame cost on WebGPU since the last one ended (update included: three.js pages render
            // from their animation loop): draw calls recorded (GLStats counts engine draws, as on GL), multi-draw ranges →
            // the draws they became, encoder submits
            _rhiFrameDraws = _rhiGl.DrawCount - _rhiMark.d;
            _rhiFrameRanges = _rhiGl.MultiDrawRanges - _rhiMark.r;
            _rhiFrameMulti = _rhiGl.MultiDrawDraws - _rhiMark.m;
            _rhiFrameSubmits = _rhiGl.SubmitCount - _rhiMark.s;
            _rhiMark = (_rhiGl.DrawCount, _rhiGl.MultiDrawRanges, _rhiGl.MultiDrawDraws, _rhiGl.SubmitCount);
            // [wave 3] the frame's last Finish + Submit runs on the submission thread while the main thread acquires the
            // surface image (or waits for frame pacing); captures and hosted runs read the back buffer right after: synchronous
            BdvEngine.Dev.FrameRec.EndOfFrame(_rhiGl, _bbColor!);   // [malleus-flicker] BDV_FRAMEREC: every frame, never waited for
            BdvEngine.Dev.Rewind.EndOfFrame(_rhiGl, _bbColor!);   // [rewind] BDV_REWIND: the last 30 s (picture, input, state) for the Rewind app
            bool shared = _hosted && HostedSurfaceEncode(fb);   // [wave 4] hosted: the frame → the host's IOSurface (GPU only)
            if (AsyncFrameEnd && _config.CapturePath == null && !_hosted && _presentCapturePath == null && Screenshot.PendingPath == null
                && Volatile.Read(ref BdvEngine.Dev.FrameCapture.Pending) == 0)
                _rhiGl.FlushAsync();
            else
                _rhiGl.Flush();
            if (_hosted)
                HostedSurfacePublish(shared);
            _rhiGl.MarkFrameEnd();   // [wave 3] frame GPU timer (FrameTiming)
            AllocPhase("alloc.submit");   // [wyrdmark-perf-render]
        }

        if (Volatile.Read(ref BdvEngine.Dev.FrameCapture.Pending) != 0 && _bbColor != null)
            BdvEngine.Dev.FrameCapture.EndOfFrame(_readFrameWgpu ??= ReadFrameWebGpu);   // [console] Shot()
        if (Screenshot.PendingPath != null && _rhiGl != null)
        {
            Screenshot.CaptureFullPpm(Screenshot.PendingPath);
            Console.WriteLine($"Saved {Screenshot.PendingPath}");
            Screenshot.PendingPath = null;
        }
        bool shotNow = _config.CapturePath != null && (CaptureGate != null ? CaptureGate() : ++_captureFrame >= _config.CaptureFrame);
        if (shotNow)
        {
            RhiHost.SavePng(_wgpu, _bbColor!, _config.CapturePath!);
            string what = _rhiScene != null ? $"draws={_rhiScene.DrawCalls} unsupported={_rhiScene.Unsupported}"
                                            : $"draws={CurrentDrawCalls + _updateDraws} gpu_draws={_rhiFrameDraws} multidraw={_rhiFrameRanges}->{_rhiFrameMulti} submits={_rhiFrameSubmits} unsupported={_rhiGl!.SkippedDraws} shaders={RhiShaderStats.Programs} shader_ms={RhiShaderStats.Milliseconds:F0} shader_failed={RhiShaderStats.Failed} | {Rhi.Shaders.GlslProgramCache.Summary()}";
            Console.WriteLine($"[capture] saved {_config.CapturePath} ({fb.X}x{fb.Y}) [webgpu] {what} errors={_wgpu.ErrorCount}");
            Console.WriteLine($"[shaders] webgpu programs={RhiShaderStats.Programs} translate_ms={RhiShaderStats.Milliseconds:F0} | {SurfaceFrame.Summary()}");   // [integration]
            SamplerBudget.PrintReport();
        }
        if (_hosted)
        {
            // [wave 3] live host: no surface — the host shows the frame itself ([wave 4] from its shared IOSurface, else by readback)
            _rhiCpuMs = (ThreadCpu.Seconds() - cpu0) * 1000;
            _rhiCpuAvg = _framesRendered <= 10 ? _rhiCpuMs : _rhiCpuAvg * 0.9 + _rhiCpuMs * 0.1;
            long te = Stopwatch.GetTimestamp();
            _wgpu.EndFrame(FramesInFlight);
            if (HostedTrace)
                HostedTraceFrame(Stopwatch.GetElapsedTime(te).TotalMilliseconds);
            return;
        }
        if (!Benchmarking && PresentThisFrame() && AcquireLogged() is { } view)
        {
            var penc = _rhiGl != null ? _rhiGl.Encoder : _wgpu.CreateCommandEncoder("present");
            _presenter!.Present(penc, _bbColor!, view);
            if (_rhiGl != null)
                _rhiGl.Flush();
            else
                _wgpu.Submit(penc.Finish());
            if (PresentCaptureNow)
            {
                // [webgpu] --present-capture: the swap-chain image itself, read back right before it is presented
                var surf = _wgpu.Surface;
                if (surf.CapturePresent() is { } px)
                    SavePresentCapture(_presentCapturePath!, px, surf.Width, surf.Height, "webgpu");
                else
                    Console.WriteLine("[present-capture] unavailable: nothing was acquired / capture is off");
            }
            _wgpu.Surface.Present();
            FrameLog.Mark(FrameLog.P.Present);
            AdaptFrameLatency();
        }
        else if (PresentCaptureNow)
        {
            if (Benchmarking)
                Console.WriteLine("[present-capture] unavailable: benchmark runs present nothing");
            else
            {
                // [wave 2] no swap-chain image this frame (the compositor had none free, under load ~1 run in 3): keep this
                // frame's image and present it again on the next frames until the surface hands one out (RetryPresentCapture)
                _presentCapturePending = true;
                _presentRetries = 0;
                _closeAfterPresentCapture = shotNow;
                Console.WriteLine($"[present-capture] no surface image this frame ({_wgpu.Surface!.LastAcquireStatus}): retrying with the same image");
            }
        }
        if (shotNow && !_presentCapturePending)
        {
            _window.Close();   // Closing ran synchronously: the device is gone
            return;
        }
        _rhiCpuMs = (ThreadCpu.Seconds() - cpu0) * 1000;
        _rhiCpuAvg = _framesRendered <= 10 ? _rhiCpuMs : _rhiCpuAvg * 0.9 + _rhiCpuMs * 0.1;   // the first frames translate shaders
        if (Benchmarking)
        {
            // --bench: the GL path's fence ring becomes wgpu's submission-index pacing (2 frames in flight)
            _bRenEnd = Stopwatch.GetTimestamp();
            _bDraws = CurrentDrawCalls + _bDrawsUpdate;   // [wave 2] + draws issued during update, as on GL
            long t0 = Stopwatch.GetTimestamp();
            AllocPhase(null);   // [wyrdmark-perf-render]
            _rhiGl?.FinishPending();   // [wave 3] (FlushAsync above) the frame is submitted before pacing on it
            _wgpu.EndFrame(FramesInFlight);
            AllocPhase("alloc.endframe");
            _bWait = Stopwatch.GetTimestamp() - t0;
            return;
        }
        _rhiGl?.FinishPending();   // [wave 3] when nothing was presented this frame
        _wgpu.EndFrame(FramesInFlight);
    }

    /// <summary>[malleus-perf2] BDV_AB: this frame rendered A, A again and B per feature (RenderAB), back buffers compared.</summary>
    private void RenderWorldAB(Vector2D<int> size, Vector2D<int> fb)
        => RenderAB.Run(() => RenderWorld(_world.Camera, size, fb, hud: true), () => { _rhiGl!.Flush(); _rhiGl.FinishPending(); return ReadFrameWebGpu(); });

    // [console] FrameCapture (EvalApi.Shot): the back buffer just submitted (GL-oriented: row 0 = bottom)
    private Func<(byte[], int, int)>? _readFrameWgpu;
    private (byte[], int, int) ReadFrameWebGpu()
    {
        if (_bbColor == null || _wgpu == null)
            return (Array.Empty<byte>(), 0, 0);
        int w = _bbColor.Width, h = _bbColor.Height;
        var buf = new byte[w * h * 4];
        _wgpu.ReadTexture(_bbColor, buf);
        return (buf, w, h);
    }

    /// <summary>[wave 3] <c>BDV_WEBGPU_ASYNC_FRAMEEND=0</c>: the frame's last submit stays on the main thread (A/B).</summary>
    private static readonly bool AsyncFrameEnd = Environment.GetEnvironmentVariable("BDV_WEBGPU_ASYNC_FRAMEEND") != "0";
    private bool _presentCapturePending, _closeAfterPresentCapture;
    private long _lastPreviewPresent;

    /// <summary>[wave 3] An offscreen run (captures, --offscreen) only previews its image in the window: presenting every frame
    /// lets the window server pace the run at the display rate (each surface image comes back at a refresh, with or without
    /// vsync — Delvehold's 230-frame shot took 16.6 ms a frame vs 9.6 on GL). It presents at most every 50 ms, plus the
    /// --present-capture frame. Windowed runs present every frame.</summary>
    // [web pacing] swap-chain frame latency 1 (WgpuSurface.FrameLatency: a frame shows on the next vsync) unless presents
    // keep missing vsync although the frame's own CPU work was short — then 2 (wgpu's default: CPU and GPU overlap one more
    // frame); back to 1 after a clean stretch, backing off and settling at 2 when 1 keeps failing (FrameLatencyPacer). Not
    // counted: the first 3 s after the first present (the page boots, bakes its art) and frames whose own work took longer
    // than an interval (the page's hitch: a deeper queue can't help).
    private long _lastPresentTicks, _firstPresentTicks;
    private readonly FrameLatencyPacer _latencyPacer = new();
    private void AdaptFrameLatency()
    {
        long now = Stopwatch.GetTimestamp();
        if (_firstPresentTicks == 0)
            _firstPresentTicks = now;
        if (_lastPresentTicks != 0 && WgpuSurface.FrameLatencyFixed == null && _config.VSync && !_offscreen && !Benchmarking)
        {
            double iv = 1000 / (DisplayRefreshHz > 0 ? DisplayRefreshHz : 60);
            double gap = Stopwatch.GetElapsedTime(_lastPresentTicks, now).TotalMilliseconds;
            double work = _frameStartTicks != 0 && _acquireStartTicks > _frameStartTicks ? Stopwatch.GetElapsedTime(_frameStartTicks, _acquireStartTicks).TotalMilliseconds : 0;   // update + render, before waiting for the image
            bool booting = Stopwatch.GetElapsedTime(_firstPresentTicks, now).TotalSeconds < 3;
            bool missed = !booting && gap > 1.5 * iv && gap < 250 && work < iv;
            if (_latencyPacer.Step(now / (double)Stopwatch.Frequency, missed, out var log))
            {
                if (log != null)
                    Console.WriteLine(log);
                WgpuSurface.FrameLatency = _latencyPacer.Latency;
                var fb = _window.FramebufferSize;
                _wgpu!.Surface!.Configure(fb.X, fb.Y, _config.VSync && !Benchmarking);
            }
        }
        _lastPresentTicks = now;
    }

    private long _acquireStartTicks;
    private GpuTextureView? AcquireLogged()
    {
        _acquireStartTicks = Stopwatch.GetTimestamp();
        if (_frameStartTicks != 0)
            LastFrameWorkMs = Stopwatch.GetElapsedTime(_frameStartTicks, _acquireStartTicks).TotalMilliseconds;
        if (_renderStartStatic != 0)
            LastRenderWorkMs = Stopwatch.GetElapsedTime(_renderStartStatic, _acquireStartTicks).TotalMilliseconds;
        FrameLog.Mark(FrameLog.P.AcqStart);
        var v = _wgpu!.Surface!.Acquire();
        FrameLog.Mark(FrameLog.P.AcqEnd);
        return v;
    }

    private bool PresentThisFrame()
    {
        if (Hidden && !PresentCaptureNow)
            return false;   // --hidden: nothing to show (no surface image is acquired)
        if (!_offscreen || _hosted || PresentCaptureNow)
            return true;
        long now = Stopwatch.GetTimestamp();
        if (_lastPreviewPresent != 0 && Stopwatch.GetElapsedTime(_lastPreviewPresent, now).TotalMilliseconds < 50)
            return false;
        _lastPreviewPresent = now;
        return true;
    }
    private int _presentRetries;

    /// <summary>[wave 2] --present-capture whose frame got no swap-chain image: present the SAME back buffer again (no new
    /// frame is rendered meanwhile) until the surface hands out an image, then capture it (and close for a --shot run).</summary>
    private void RetryPresentCapture()
    {
        var surf = _wgpu!.Surface!;
        if (surf.Acquire() is { } view)
        {
            var penc = _rhiGl != null ? _rhiGl.Encoder : _wgpu.CreateCommandEncoder("present");
            _presenter!.Present(penc, _bbColor!, view);
            if (_rhiGl != null)
                _rhiGl.Flush();
            else
                _wgpu.Submit(penc.Finish());
            if (surf.CapturePresent() is { } px)
            {
                SavePresentCapture(_presentCapturePath!, px, surf.Width, surf.Height, "webgpu");
                Console.WriteLine($"[present-capture] (after {_presentRetries + 1} retries)");
            }
            else
                Console.WriteLine("[present-capture] unavailable: nothing was acquired / capture is off");
            surf.Present();
            _presentCapturePending = false;
        }
        else if (++_presentRetries >= 120)
        {
            Console.WriteLine($"[present-capture] unavailable: no surface image in {_presentRetries} attempts (last status {surf.LastAcquireStatus})");
            _presentCapturePending = false;
        }
        if (!_presentCapturePending && _closeAfterPresentCapture)
        {
            _window.Close();
            return;
        }
        _wgpu.EndFrame(FramesInFlight);
    }

    /// <summary>Offscreen decision for WebGPU: the back buffer is always offscreen; this only decides its size
    /// (exactly <see cref="EngineConfig.Size"/> × dpr for captures / --offscreen, else the window's framebuffer).</summary>
    private void DecideOffscreenWebGpu()
    {
        _offDecided = true;
        var argv = BdvEngine.Dev.LiveHosting.CommandLineArgs();
        var want = _config.Size;
        _offscreen = WillRenderOffscreen(argv);   // [wave 3] live host: always a back buffer of exactly the requested size
        if (!_offscreen)
            return;
        float dpr = OffscreenPixelRatio(argv);   // as on GL
        _offW = want.X;
        _offH = want.Y;
        _offFbW = Math.Max(1, (int)MathF.Round(want.X * dpr));
        _offFbH = Math.Max(1, (int)MathF.Round(want.Y * dpr));
        Console.WriteLine($"[offscreen] [webgpu] rendering {_offW}x{_offH} (x{dpr:0.##} = {_offFbW}x{_offFbH} px)");
        // [wave 3] the window only previews an offscreen run (PresentThisFrame): no vsync on its surface
        if (!_hosted && !Benchmarking && !Hidden && _wgpu?.Surface is { } surf && _window.FramebufferSize is { X: > 0, Y: > 0 } wfb)
            surf.Configure(wfb.X, wfb.Y, vsync: false);
        _game.OnResize();
    }

    private void DrawWebGpuStats(int viewportW)
    {
        // [malleus-topstrip] anchored by its top-RIGHT corner: it grows leftward with its text and is never cut by the window's edge
        ImGui.SetNextWindowPos(new Vector2(viewportW - 8, 8), ImGuiCond.Always, new Vector2(1, 0));
        var flags = ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoMove
                  | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.AlwaysAutoResize
                  | ImGuiWindowFlags.NoInputs;   // [malleus-devhub] a readout: it never takes the mouse (it sat over a game panel's tabs and ate their clicks)
        ImGui.Begin("##webgpu_stats", flags);
        var color = CurrentFps >= 55 ? new Vector4(0.3f, 1f, 0.3f, 1f) : CurrentFps >= 30 ? new Vector4(1f, 0.85f, 0.3f, 1f) : new Vector4(1f, 0.4f, 0.4f, 1f);
        ImGui.TextColored(color, CurrentFps > 0 ? $"{CurrentFps} FPS  (WebGPU)" : "-- FPS  (WebGPU)");
        ImGui.Text($"{CurrentDrawCalls} draw calls");
        // [wave 3] FrameTiming: the GPU time shares the CPU line, so the box keeps its height (gates crop the top 10 %)
        if (_rhiGl?.GpuFrameMs > 0)
            ImGui.Text($"render CPU {_rhiCpuAvg:F2} ms  GPU {_rhiGl.GpuFrameMs:F2} ms");
        else
            ImGui.Text($"render CPU {_rhiCpuAvg:F2} ms");
        long notPorted = _rhiScene?.Unsupported ?? _rhiGl?.SkippedDraws ?? 0;
        if (notPorted > 0)
            ImGui.TextColored(new Vector4(1f, 0.7f, 0.3f, 1f), _rhiScene != null ? $"{notPorted} objects not ported" : $"{notPorted} draws skipped");
        var wp = ImGui.GetWindowPos(); var ws = ImGui.GetWindowSize(); StatsBox = new Vector4(wp.X, wp.Y, ws.X, ws.Y);
        ImGui.End();
    }

    private void OnClosingWebGpu()
    {
        if (_webGpuFellBack)
            return;   // [wave 4] closed from OnLoadWebGpu before anything was created
        _shutDown = true;   // [wyrdmark-lead] nothing later in this frame touches the GPU (see Engine._shutDown)
        EditorShutdown();   // [wave 3 editor] persist layout / editor state
        _game.OnShutdown();
        WebHooks.CloseWebViews?.Invoke();   // [web-view] native web views close with the window (their sound stops)
        WebHooks.TerminateJsWorkers?.Invoke();   // worker threads end with the game (a hosted run then unloads)
        AudioManager.Shutdown();
        _wgpu?.WaitIdle();
        Rhi.Shaders.PipelinePrecache.Stop();   // [malleus-perf] its thread must not create pipelines on a device being torn down
        _rhiImgui?.Dispose();
        _rhiScene?.Dispose();
        if (_rhiGl != null)
        {
            _pipeline?.Dispose();
            _pipeline = null;   // [pipeline]
            _meshRenderer?.Dispose();
            _postFx?.Dispose();
            _defaultShader?.Dispose();
            _rhiGl.Dispose();
        }
        _presenter?.Dispose();
        _bbColor?.Dispose();
        _bbDepth?.Dispose();
        InputManager.Shutdown();
        _input.Dispose();
        _wgpu?.Dispose();
        _glHost?.Dispose();
    }
}

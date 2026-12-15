using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.Windowing;

namespace BdvEngine;

// [wave 3] Hosted mode on the WebGPU backend: Engine.Run() under the live host (tools/Live, tools/bdv-editor) with
// BDV_BACKEND=webgpu or --webgpu in the run's arguments. Same contract as RunHosted (Dev/LiveHosting.cs): the host steps
// frames, reads them back and presents them in its own GL window; input comes from that window.
//   * a headless WgpuDevice (no surface) per run; the frame is the normal WebGPU frame (OnRenderWebGpu: world or editor,
//     ImGui through RhiImGui) into an offscreen back buffer of exactly EngineConfig.Size × dpr (the presenter's size for an
//     editor host);
//   * a hidden window (no GL context since wave 4): the input source of a headless host;
//   * [wave 4] a visible host gets each frame in its shared IOSurface, copied on the GPU (WgpuSharedSurface); "readback"
//     copies the back buffer out (bottom-up RGBA, as GL's glReadPixels) for screenshots and hosts without a surface;
//   * teardown releases every GPU object this run made and the device (each run is a collectible copy of the engine:
//     nothing may survive a reload).
public sealed partial class Engine
{
    private void RunHostedWebGpu(IDictionary<string, object?> host)
    {
        _hosted = true;
        var presenter = host.TryGetValue("presenter", out var pv) ? pv as IWindow : null;
        _presenterWindow = presenter;   // [web-view] native web views live in the window the player sees
        InitHostDpr(host, presenter);   // [fontsharp] no --dpr: the visible window's pixels (HostedTrackPresenter)
        if (host.TryGetValue("mute", out var mv) && mv is true)
            AudioManager.Disabled = true;
        _liveOverlay = host.TryGetValue("overlay", out var ov) ? ov as Func<string?> : null;
        var drive = (Action<IDictionary<string, object?>>)host["drive"]!;
        // [wave 4] the host's shared IOSurface (macOS, a visible host): frames go there on the GPU instead of being read back
        _hostSurfaceFor = host.TryGetValue("surfaceFor", out var sfv) ? sfv as Func<int, int, IntPtr> : null;
        _hostSurfaceBound = host.TryGetValue("surfaceBound", out var sbv) ? sbv as Action<IntPtr> : null;

        // The host owns capturing: keep the program's own --shot request as data, switch the capture-and-close path off.
        var capture = (_config.CapturePath, _config.CaptureFrame);
        _config.CapturePath = null;

        var options = WindowOptions.Default;
        options.Title = _config.Title + " [WebGPU]";
        options.Size = new Vector2D<int>(64, 64);   // never shown
        options.IsVisible = false;
        // [wave 4] no GL context (phase A's A/B renderer excepted): the hidden window is only the input source of a headless host
        options.API = PhaseARenderer ? new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(4, 1)) : GraphicsAPI.None;
        options.VSync = false;
        options.ShouldSwapAutomatically = false;
        _window = Window.Create(options);
        _window.Initialize();
        // headless: park the hidden window off-screen, so the real mouse never lands on the game or the editor's panels
        if (presenter == null)
        {
            try
            {
                _window.Position = new Vector2D<int>(-30000, -30000);
            }
            catch { }
        }
        _window.GLContext?.MakeCurrent();
        _inputView = presenter ?? (IView)_window;   // [focus] its window blur / focus reach the DOM too
        _hostInput = _inputView.CreateInput();
        MapPresenterInput(presenter);   // the visible window letterboxes the target: map its mouse back (Engine.Live.cs)

        bool loaded = false;
        try
        {
            OnLoadWebGpu();
            loaded = true;
            if (_wgpu != null && (_hostSurfaceFor != null || host.ContainsKey("sharedSurface")))
                _sharedSurface = Rhi.WebGpu.WgpuSharedSurface.TryCreate(_wgpu);
            EditorHostedSize();       // [editor] an editor host renders the whole editor window: target = the presenter's size
            DecideOffscreenWebGpu();  // before the first update, so the viewport is the target size from frame 1
            var ops = new Dictionary<string, object?>
            {
                ["window"] = _window,
                ["frame"] = (Func<double, int>)(dt =>
                {
                    HostedTrackPresenter();   // [fontsharp]
                    OnUpdate(dt);
                    OnRenderWebGpu(dt);
                    return _window.IsClosing ? 1 : 0;
                }),
                ["readback"] = (Func<byte[]?, (byte[], int, int)>)HostedReadbackWebGpu,
                ["stats"] = (Func<(int, int, int, int, int, int)>)(() =>
                    (CurrentDrawCalls, CurrentFps, Gfx.WindowWidth, Gfx.WindowHeight, Gfx.FramebufferWidth, Gfx.FramebufferHeight)),
                ["capture"] = capture,
                ["editor"] = EditorRpc(),
                ["console"] = (Func<string>)(() => BdvEngine.Js.JsDiag.ToJson().ToJsonString()),   // the run-time console (gaps, errors): /status "console"
                ["backend"] = "webgpu",
                ["publishMs"] = (Func<double>)(() => _sharedSurface?.LastPublishMs ?? 0),   // [wave 4] the shared-surface blit's main-thread cost
            };
            BdvEngine.Dev.EvalService.AddHostOps(ops);   // [console] "eval" / "evalState" / "evalPump" (docs/native/console.md)
            drive(ops);
        }
        finally
        {
            try
            {
                _window.GLContext?.MakeCurrent();
            }
            catch { /* context already gone */ }
            void Step(Action a)
            {
                try
                {
                    a();
                }
                catch (Exception e) { Console.Error.WriteLine($"[live] teardown: {e.GetType().Name}: {e.Message}"); }
            }
            if (loaded)
                Step(EditorShutdown);
            if (loaded)
                Step(_game.OnShutdown);
            Step(() => WebHooks.TerminateJsWorkers?.Invoke());   // a worker thread still running keeps the run loaded
            Step(AudioManager.Shutdown);
            Step(() => _wgpu?.WaitIdle());
            // [malleus-glue] the pipeline precache thread must be done before the device goes (it created pipelines on a destroyed
            // device after a hot reload: wgpu aborted the host), and the run's exit hooks run now, not at the host's exit (#50, #51)
            Step(Rhi.Shaders.PipelinePrecache.Stop);
            Step(BdvEngine.Dev.LiveHosting.RunAtExit);
            Step(() => _rhiImgui?.Dispose());
            Step(() => _meshRenderer?.Dispose());
            Step(() => _postFx?.Dispose());
            Step(() => _defaultShader?.Dispose());
            Step(() => _rhiScene?.Dispose());
            Step(() => { HostedSurfaceReport(IntPtr.Zero); _sharedSurface?.Dispose(); _sharedSurface = null; });   // [wave 4]
            Step(() => _rhiGl?.Dispose());         // every texture / buffer / renderbuffer / sampler the run made
            Step(() => _bbColor?.Dispose());
            Step(() => _bbDepth?.Dispose());
            // [wave 4] everything the run created and never disposed (games rarely dispose Shaders, meshes, textures …):
            // pipelines, bind groups, layouts, samplers and shader modules each hold the device alive past wgpuDeviceDestroy
            Step(() => { int n = _wgpu?.ReleaseTracked() ?? 0; if (HostedTrace) Console.WriteLine($"[hosted-trace] teardown released {n} GPU objects"); });
            Step(InputManager.Shutdown);
            Step(() => _hostInput?.Dispose());
            // The run never disposes most of its Shaders (their pipelines / bind groups keep buffers and textures alive): destroy
            // the device first — wgpu then frees every buffer and texture it made, whoever still holds a handle — so nothing
            // GPU-side survives the reload (measured: +130 MB of IOAccelerator memory per reload without it).
            Step(() => { if (_wgpu != null) DestroyDevice(_wgpu); });
            Step(() => _wgpu?.Dispose());
            Step(Rhi.WebGpu.Native.WgpuLibrary.DetachLog);   // [malleus-sweep] #101: no pointer into this run's (soon unloaded) code stays in wgpu-native
            Step(() => _gl?.Dispose());
            Step(_window.Dispose);   // the GL resource host's context
            _rhiImgui = null;
            _rhiGl = null;
            _wgpu = null;
            _bbColor = _bbDepth = null;
        }
    }

    private Rhi.WebGpu.WgpuSharedSurface? _sharedSurface;   // [wave 4] hosted present through the host's IOSurface
    private Func<int, int, IntPtr>? _hostSurfaceFor;          // [wave 4] live host (not an editor): an IOSurface of a given size
    private Action<IntPtr>? _hostSurfaceBound;

    /// <summary>[wave 4] Before the hosted frame's submit: make sure the shared IOSurface (if the host offers one) matches the
    /// back buffer, and record the copy into it. An editor host binds its window-sized surface in EditorTrackHostedSize; a
    /// plain live host is asked for a surface of the back buffer's size here. False: present by readback.</summary>
    private bool HostedSurfaceEncode(Vector2D<int> fb)
    {
        if (_sharedSurface is not { } ss || _rhiGl == null || _bbColor == null)
            return false;
        if (_hostSurfaceFor != null && !BdvEngine.Dev.LiveHosting.IsEditorHost)
        {
            IntPtr want = _hostSurfaceFor(fb.X, fb.Y);
            if (want != ss.Surface || ss.Width != fb.X || ss.Height != fb.Y)
            {
                bool ok = want != IntPtr.Zero && ss.Bind(want, fb.X, fb.Y);
                if (!ok)
                {
                    ss.Bind(IntPtr.Zero, 0, 0);
                    _hostSurfaceFor = null;
                }   // refused: readback from now on
                HostedSurfaceReport(IntPtr.Zero);   // until its first frame is in (HostedSurfacePublish)
            }
        }
        return ss.Surface != IntPtr.Zero && ss.Encode(_rhiGl.Encoder, _bbColor);
    }

    /// <summary>[wave 4] After the hosted frame's submit: blit into the shared IOSurface; once it holds a frame, tell the host
    /// to show it instead of reading frames back.</summary>
    private void HostedSurfacePublish(bool encoded)
    {
        // also without a new frame (every staging slot busy): finished frames still have to move on
        if (_sharedSurface is not { } ss || ss.Surface == IntPtr.Zero)
            return;
        if (ss.Publish() && ss.HasFrame && _reportedSurface != ss.Surface)
            HostedSurfaceReport(ss.Surface);
    }

    private static readonly bool HostedTrace = Environment.GetEnvironmentVariable("BDV_HOSTED_TRACE") == "1";
    private double _trPublish, _trEnd; private int _trN;
    /// <summary>[wave 4] <c>BDV_HOSTED_TRACE=1</c>: every 120 hosted frames, the shared-surface publish and EndFrame costs.</summary>
    private void HostedTraceFrame(double endMs)
    {
        _trPublish += _sharedSurface?.LastPublishMs ?? 0;
        _trEnd += endMs;
        if (++_trN < 120)
            return;
        Console.WriteLine($"[hosted-trace] publish {_trPublish / _trN:F3} ms, endframe {_trEnd / _trN:F3} ms (avg of {_trN}), surface frames skipped {_sharedSurface?.SkippedFrames ?? 0} gpu {_rhiGl?.GpuFrameMs:F2} ms {_sharedSurface?.DebugState()}");
        _trPublish = _trEnd = 0;
        _trN = 0;
    }

    private IntPtr _reportedSurface;
    private void HostedSurfaceReport(IntPtr surface)
    {
        if (_reportedSurface == surface)
            return;
        _reportedSurface = surface;
        _hostSurfaceBound?.Invoke(surface);
    }

    private static unsafe void DestroyDevice(Rhi.WebGpu.WgpuDevice d)
    {
        Rhi.WebGpu.Native.Wgpu.DeviceDestroy(d.NativeDevice);
        Rhi.WebGpu.Native.Wgpu.DevicePoll(d.NativeDevice, true, null);   // lets wgpu lose the device and free its resources now
    }

    private (byte[], int, int) HostedReadbackWebGpu(byte[]? buffer)
    {
        if (!_offDecided || _bbColor == null || _wgpu == null)
            return (buffer ?? Array.Empty<byte>(), 0, 0);
        int w = _bbColor.Width, h = _bbColor.Height, need = w * h * 4;
        if (buffer == null || buffer.Length < need)
            buffer = new byte[need];
        _wgpu.ReadTexture(_bbColor, buffer.AsSpan(0, need));   // GL-oriented: row 0 = bottom, as glReadPixels; [wave 3] no per-frame allocation
        return (buffer, w, h);
    }
}

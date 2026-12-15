using System.Numerics;
using BdvEngine.Dev;
using ImGuiNET;
using Silk.NET.Input;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;

namespace BdvEngine;

// Hosted mode: Engine.Run() under the live host (tools/Live). See Dev/LiveHosting.cs for the contract.
public sealed partial class Engine
{
    private bool _hosted;
    private IInputContext? _hostInput;
    private IView? _inputView;   // [focus] the view the host's input comes from
    private IView? _hostView;
    private Func<string?>? _liveOverlay;
    private float _hostDpr;

    /// <summary>The live host's visible window shows the target scaled to fit and centred (tools/Live Presenter.BlitAndSwap), so
    /// its mouse arrives in that window's points. Map it back into target coordinates — without this, a window the OS clamped
    /// below the target's size (a 1600×900 target in a 1600×810 window: 90 %, 80-pt bars) puts every hover and click tens of
    /// pixels off, worst at the edges. A window the target's exact size (or an editor host, whose target is the window) is
    /// left alone.</summary>
    private void MapPresenterInput(IWindow? presenter)
    {
        InputManager.MapWindowPoint = presenter == null ? null : p =>
        {
            var ws = presenter.Size;
            var t = _config.Size;
            if (ws.X <= 0 || ws.Y <= 0 || t.X <= 0 || t.Y <= 0 || (ws.X == t.X && ws.Y == t.Y))
                return p;
            float k = MathF.Min(ws.X / (float)t.X, ws.Y / (float)t.Y);
            float dx = (ws.X - t.X * k) / 2, dy = (ws.Y - t.Y * k) / 2;
            return new Vector2((p.X - dx) / k, (p.Y - dy) / k);
        };
    }

    /// <summary>Run inside the live host: a hidden window provides a private GL context (destroyed with the
    /// run → every GPU object goes with it), rendering goes to an offscreen target of exactly
    /// <see cref="EngineConfig.Size"/>, input comes from the host's visible window, and the host steps frames.</summary>
    private void RunHosted(IDictionary<string, object?> host)
    {
        _hosted = true;
        var presenter = host.TryGetValue("presenter", out var pv) ? pv as IWindow : null;
        _presenterWindow = presenter;   // [web-view] native web views live in the window the player sees
        InitHostDpr(host, presenter);   // [fontsharp] no --dpr: the visible window's pixels (HostedTrackPresenter)
        if (host.TryGetValue("mute", out var mv) && mv is true)
            AudioManager.Disabled = true;
        _liveOverlay = host.TryGetValue("overlay", out var ov) ? ov as Func<string?> : null;
        var drive = (Action<IDictionary<string, object?>>)host["drive"]!;

        // The host owns capturing (it decides when and where): keep the program's own --shot request
        // as data and switch the engine's capture-and-close path off.
        var capture = (_config.CapturePath, _config.CaptureFrame);
        _config.CapturePath = null;

        var options = WindowOptions.Default;
        options.Title = _config.Title;
        options.Size = new Vector2D<int>(64, 64);   // never shown; everything renders into the offscreen FBO
        options.IsVisible = false;
        options.API = new GraphicsAPI(ContextAPI.OpenGL, ContextProfile.Core, ContextFlags.ForwardCompatible, new APIVersion(4, 1));
        options.PreferredDepthBufferBits = 24;
        options.VSync = false;
        options.ShouldSwapAutomatically = false;
        _window = Window.Create(options);
        _window.Initialize();
        // Headless (no presenter): park the hidden window far off-screen, so the real mouse — whose position GLFW still
        // reports relative to this window — never lands on the game or on the editor's panels.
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
        MapPresenterInput(presenter);
        // ImGui sizes its display from the view it is given: the host wraps the hidden window in a view that
        // reports the offscreen target instead (the wrapper type lives in the host, so nothing in this
        // collectible copy of the engine is cached by DispatchProxy — that would keep the run loaded forever).
        _hostView = host.TryGetValue("viewProxy", out var vp) && vp is Func<IView, Func<Vector2D<int>>, Func<Vector2D<int>>, IView> makeView
            ? makeView(_window, () => _config.Size, HostedFramebufferSize)
            : _window;

        bool loaded = false;
        try
        {
            OnLoad();
            loaded = true;
            EditorHostedSize();   // [editor] an editor host renders the whole editor window: target = the presenter's size
            DecideOffscreen();   // before the first update, so the viewport is the target size from frame 1
            var ops = new Dictionary<string, object?>
            {
                ["window"] = _window,
                ["frame"] = (Func<double, int>)(dt =>
                {
                    HostedTrackPresenter();   // [fontsharp]
                    OnUpdate(dt);
                    OnRender(dt);
                    return _window.IsClosing ? 1 : 0;
                }),
                ["readback"] = (Func<byte[]?, (byte[], int, int)>)HostedReadback,
                ["stats"] = (Func<(int, int, int, int, int, int)>)(() =>
                    (CurrentDrawCalls, CurrentFps, Gfx.WindowWidth, Gfx.WindowHeight, Gfx.FramebufferWidth, Gfx.FramebufferHeight)),
                ["capture"] = capture,
                ["editor"] = EditorRpc(),   // [editor] Func<string, string, string>: /editor/* endpoints (null when no editor)
                ["console"] = (Func<string>)(() => BdvEngine.Js.JsDiag.ToJson().ToJsonString()),   // the run-time console (gaps, errors): /status "console"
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
            // OnClosing's steps, each guarded: a throwing OnShutdown must not leave the audio device open.
            void Step(Action a)
            {
                try
                {
                    a();
                }
                catch (Exception e) { Console.Error.WriteLine($"[live] teardown: {e.GetType().Name}: {e.Message}"); }
            }
            if (loaded)
                Step(EditorShutdown);   // [editor] hand the editor state to the host before the run unloads
            if (loaded)
                Step(_game.OnShutdown);
            Step(() => WebHooks.TerminateJsWorkers?.Invoke());   // a worker thread still running keeps the run loaded
            Step(AudioManager.Shutdown);
            Step(BdvEngine.Dev.LiveHosting.RunAtExit);   // [malleus-glue] the run's exit hooks (no process-wide ProcessExit handler: #51)
            Step(() => _imgui?.Dispose());
            Step(() => _meshRenderer?.Dispose());
            Step(() => _postFx?.Dispose());
            Step(() => _defaultShader?.Dispose());
            Step(InputManager.Shutdown);
            Step(() => _hostInput?.Dispose());
            Step(() => _gl?.Dispose());
            Step(Rhi.WebGpu.Native.WgpuLibrary.DetachLog);   // [malleus-sweep] #101: a probe may have loaded wgpu-native (a no-op if not)
            Step(_window.Dispose);   // destroys the run's GL context: textures, buffers, programs, FBOs — all freed
        }
    }

    private Vector2D<int> HostedFramebufferSize()
    {
        if (_offDecided && _offscreen && _offFbW > 0 && _offFbH > 0)
            return new Vector2D<int>(_offFbW, _offFbH);   // [fontsharp] the target as it is
        var s = _config.Size;
        return new Vector2D<int>(Math.Max(1, (int)MathF.Round(s.X * _hostDpr)), Math.Max(1, (int)MathF.Round(s.Y * _hostDpr)));
    }

    /// <summary>[fontsharp] The live host passed no pixel ratio (<c>dpr</c> 0: no <c>--dpr</c>) and shows the run in a visible
    /// window: the run's pixel ratio follows that window (<see cref="HostedTrackPresenter"/>) instead of a fixed 1.</summary>
    private bool _hostDprAuto;

    /// <summary>[fontsharp] The hosted run's pixel ratio: the host's <c>--dpr</c>; without one, a visible host's window decides it
    /// (<see cref="HostedTrackPresenter"/>; until its first frame the window's backing scale, or the ratio that fits the target
    /// into it), a headless one renders at 1.</summary>
    private void InitHostDpr(IDictionary<string, object?> host, IWindow? presenter)
    {
        float given = host.TryGetValue("dpr", out var dv) && dv is float f ? f : 1f;
        _hostDprAuto = given <= 0 && presenter != null;
        _hostDpr = given > 0 ? given : 1f;
        if (_hostDprAuto && PresenterFit(presenter!) is { } fit)
            _hostDpr = fit.dpr;
    }

    /// <summary>[fontsharp] The pixel ratio at which the target (<see cref="EngineConfig.Size"/> CSS px / points) covers the visible
    /// window's letterboxed picture pixel for pixel, and the target's size in pixels then (never larger than the window's
    /// framebuffer: the presenter shows it 1:1, Presenter.BlitAndSwap's nearest path). Null while the window has no size yet.</summary>
    private (float dpr, int w, int h)? PresenterFit(IWindow presenter)
    {
        var fb = presenter.FramebufferSize;
        var s = _config.Size;
        if (fb.X <= 0 || fb.Y <= 0 || s.X <= 0 || s.Y <= 0)
            return null;
        float fit = Math.Clamp(MathF.Min(fb.X / (float)s.X, fb.Y / (float)s.Y), 0.25f, 4f);
        int w = Math.Clamp((int)MathF.Round(s.X * fit), 1, fb.X), h = Math.Clamp((int)MathF.Round(s.Y * fit), 1, fb.Y);
        return (w / (float)s.X, w, h);
    }

    /// <summary>
    /// [fontsharp] Before each hosted frame (live host without <c>--dpr</c>, visible window): render the target at the pixel ratio
    /// the window shows it at — its backing scale when the window has the target's size (Retina: 2), less when the OS clamped
    /// the window (a 1600×900 game in a 1470×810-point window: 1.8) — so the window's picture is the frame 1:1 (it was a dpr-1
    /// frame stretched ×1.8 with bilinear filtering: every text edge smeared). The logical size stays
    /// <see cref="EngineConfig.Size"/> (layout, input mapping and captures' CSS sizes unchanged); a window resized or moved to
    /// another screen re-sizes the target.
    /// </summary>
    private void HostedTrackPresenter()
    {
        if (!_hostDprAuto || !_offDecided || !_offscreen || _presenterWindow is not { } p || BdvEngine.Dev.LiveHosting.IsEditorHost)
            return;
        if (PresenterFit(p) is not { } fit || (fit.w == _offFbW && fit.h == _offFbH))
            return;
        _hostDpr = fit.dpr;
        _offFbW = fit.w;
        _offFbH = fit.h;
        if (_wgpu == null)
            RebuildHostedGlTarget();   // WebGPU: the next frame's EnsureBackBuffer re-creates the back buffer
        Console.WriteLine($"[live] pixel ratio follows the window: {_offW}x{_offH} x{_hostDpr:0.###} = {_offFbW}x{_offFbH} px (window {p.Size.X}x{p.Size.Y} pt, {p.FramebufferSize.X}x{p.FramebufferSize.Y} px)");
        try
        {
            _game.OnResize();
        }
        catch (Exception e) { Console.Error.WriteLine($"[live] OnResize: {e.Message}"); }
    }

    /// <summary>[fontsharp] GL hosted run: the offscreen FBO again at <c>_offFbW × _offFbH</c>.</summary>
    private void RebuildHostedGlTarget()
    {
        var gl = _gl;
        if (gl == null || _offFbo == 0)
            return;
        gl.DeleteFramebuffer(_offFbo);
        if (_offColor != 0)
            gl.DeleteRenderbuffer(_offColor);
        if (_offDepth != 0)
            gl.DeleteRenderbuffer(_offDepth);
        _offFbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _offFbo);
        _offColor = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _offColor);
        gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.Rgba8, (uint)_offFbW, (uint)_offFbH);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _offColor);
        _offDepth = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _offDepth);
        gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.Depth24Stencil8, (uint)_offFbW, (uint)_offFbH);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, RenderbufferTarget.Renderbuffer, _offDepth);
        Gfx.DefaultFramebuffer = _offFbo;
    }

    private unsafe (byte[], int, int) HostedReadback(byte[]? buffer)
    {
        if (!_offDecided)
            return (buffer ?? Array.Empty<byte>(), 0, 0);
        int w = _offFbW, h = _offFbH;
        int need = w * h * 4;
        if (buffer == null || buffer.Length < need)
            buffer = new byte[need];
        _gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, Gfx.DefaultFramebuffer);
        _gl.PixelStore(PixelStoreParameter.PackAlignment, 4);
        fixed (byte* p = buffer)
            _gl.ReadPixels(0, 0, (uint)w, (uint)h, PixelFormat.Rgba, PixelType.UnsignedByte, p);
        _gl.BindFramebuffer(FramebufferTarget.Framebuffer, Gfx.DefaultFramebuffer);
        return (buffer, w, h);
    }

    /// <summary>The host's status text (compile errors, crash) over the frame, inside the ImGui pass.</summary>
    private void DrawLiveOverlay(int viewportW, int viewportH)
    {
        var text = _liveOverlay?.Invoke();
        if (string.IsNullOrEmpty(text))
            return;
        ImGui.SetNextWindowPos(new Vector2(8, 8), ImGuiCond.Always);
        ImGui.SetNextWindowSizeConstraints(new Vector2(200, 0), new Vector2(MathF.Max(240, viewportW - 16), MathF.Max(80, viewportH - 16)));
        ImGui.SetNextWindowBgAlpha(0.86f);
        var flags = ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize
                  | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav
                  | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoInputs;
        ImGui.Begin("##bdv_live_overlay", flags);
        var lines = text.Split('\n');
        ImGui.TextColored(new Vector4(1f, 0.45f, 0.4f, 1f), lines[0]);
        ImGui.PushTextWrapPos(MathF.Max(240, viewportW - 32));
        for (int i = 1; i < lines.Length && i < 40; i++)
            ImGui.TextUnformatted(lines[i]);
        ImGui.PopTextWrapPos();
        ImGui.End();
    }
}

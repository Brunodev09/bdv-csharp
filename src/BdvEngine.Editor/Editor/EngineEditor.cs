using System.Numerics;
using ImGuiNET;
using Silk.NET.Maths;
using Silk.NET.OpenGL;

namespace BdvEngine.Editor;

/// <summary>
/// [editor] The docked editor's side of one engine (core: Core/Engine.Editor.cs calls these from the frame). The shell
/// (<see cref="EditorShell"/>) is made on first need: an available-but-closed editor costs one key test per frame.
/// </summary>
internal sealed class EngineEditor : IEngineEditor
{
    private readonly Engine _engine;
    private EditorShell? _shell;
    private SceneEditor? _sceneEditor;
    private bool _editorAvailable;
    private bool _f1WasDown;

    public EngineEditor(Engine engine) => _engine = engine;

    /// <summary>The docked editor of this run (null until it is first opened).</summary>
    public EditorShell? Shell => _shell;

    /// <summary>The in-game scene editor (F1), or null when the editor is off.</summary>
    public SceneEditor? CurrentSceneEditor => _sceneEditor;

    public bool FontsWanted
    {
        get; set;
    }

    /// <summary>True when this run opens straight into the editor: the editor host, <c>--editor</c>, or
    /// <see cref="EngineConfig.EditorVisible"/>.</summary>
    private bool StartsOpen()
        => _engine.EditorConfig.EditorVisible || SceneEditor.RequestedOnCommandLine || EditorHostLink.HostedEditor;

    private bool Available() => _engine.EditorConfig.Editor || StartsOpen();

    public void ConfigureImGui()
    {
        if (!Available() || !StartsOpen())
            return;
        EditorTheme.ConfigureIo(EditorTheme.InitialPixelRatio(_engine));
        FontsWanted = false;
    }

    public void Load()
    {
        _editorAvailable = Available();
        if (!_editorAvailable)
            return;
        _sceneEditor = new SceneEditor(_engine);
        SceneEditor.Active = _sceneEditor;
        if (StartsOpen())
        {
            var shell = EnsureShell();
            shell.EnterEditModeAtBoot();   // a standard project opens in edit mode: its scripts start on Play
            if (!EditorTheme.FontsLoaded)
                FontsWanted = true;
            shell.Activate();
        }
        // Otherwise nothing is created until F1: an available-but-closed editor costs one key test per frame.
    }

    /// <summary>The shell, created on first use (F1, or code calling <see cref="SceneEditor"/>).</summary>
    public EditorShell EnsureShell() => _shell ??= new EditorShell(_engine, EditorHostLink.Create());

    public bool Update(double delta)
    {
        if (!_editorAvailable)
            return false;
        var shell = _shell;
        if (shell == null)
        {
            bool f1 = InputManager.IsKeyDownRaw(Key.F1);
            if (f1 && !_f1WasDown)
            {
                shell = EnsureShell();
                shell.SuppressToggleUntilRelease();
                shell.Activate();
            }
            _f1WasDown = f1;
            if (shell == null)
                return false;
        }
        if (_engine.EditorIsHosted && shell.Host != null)
            _engine.EditorTrackHostedSize(shell.Host, editorOpen: shell.Active);
        shell.PollToggle();
        if (!shell.Active)
        {
            InputManager.Routed = false;
            return false;
        }
        // the game ticks see the size they render at (the Viewport panel's), not the editor window's: a web page laid
        // out in the update at one size and painted at another re-laid itself out (and fired resize) twice a frame
        using (new PageScope(shell))
            shell.Update(delta);       // calls EditorTick 0..n times
        InputManager.EndFrame();
        return true;
    }

    public Vector2D<int>? ViewportSize()
    {
        var shell = _shell;
        if (shell is not { Active: true })
            return null;
        var s = shell.Viewport.LogicalSize;
        return new Vector2D<int>(s.X, s.Y);
    }

    public bool Render(double delta, Vector2D<int> size, Vector2D<int> fb)
    {
        var shell = _shell;
        if (shell is not { Active: true })
            return false;
        var ctx = _engine.EditorContext;
        var world = _engine.EditorWorld;

        float dpr = size.X > 0 ? fb.X / (float)size.X : 1f;
        var vp = shell.Viewport;
        var ls = vp.LogicalSize;
        int vfw = Math.Max(1, (int)MathF.Round(ls.X * dpr)), vfh = Math.Max(1, (int)MathF.Round(ls.Y * dpr));
        bool resized = vp.EnsureTarget(ls.X, ls.Y, vfw, vfh);
        if (resized)
        {
            try
            {
                _engine.EditorGame.OnResize();
            }
            catch (Exception e) { Console.Error.WriteLine($"[editor] OnResize: {e.Message}"); }
        }

        // ── 1. the game, into the Viewport panel's texture ──
        // [wave 3 editor] through the engine's GfxContext: the same GL calls on GL, RhiGl's framebuffers / passes on
        // WebGPU
        uint outer = Gfx.DefaultFramebuffer;
        Gfx.DefaultFramebuffer = vp.Fbo;
        Gfx.WindowWidth = ls.X;
        Gfx.WindowHeight = ls.Y;
        Gfx.FramebufferWidth = vfw;
        Gfx.FramebufferHeight = vfh;
        ctx.BindFramebuffer(FramebufferTarget.Framebuffer, vp.Fbo);
        var cam = shell.RenderCamera;
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var shading = vp.BeginShading();   // View > Shading: unlit / wireframe (restored right after)
        // the camera-space overlay (first-person arms) belongs to the game camera: not drawn through the editor's
        var overlay = world.Scene.Overlay;
        bool hideOverlay = !vp.UsingGameCamera && shell.Settings.HideOverlayInEditorCamera && overlay.Visible;
        if (hideOverlay)
            overlay.Visible = false;
        // a web page paused (no game tick since its last picture): that picture again — the page draws only in its own
        // frames
        bool page = shell.Three is { Active: true }, held = page && !resized && vp.HoldsPageFrame(shell.GameTicks);
        if (held)
        {
            shading?.Dispose();
            vp.ShowHeldPageFrame();
        }
        else
        {
            try
            {
                var viewportOrigin = new Vector2D<int>(ls.X, ls.Y);
                var viewportSize = new Vector2D<int>(vfw, vfh);
                _engine.EditorRenderWorld(cam, viewportOrigin, viewportSize, hud: shell.ShowGameHud);
            }
            catch (Exception e) { shell.ReportFrameError("render", e); }
            finally { shading?.Dispose(); if (hideOverlay) overlay.Visible = true; }
            if (page)
                vp.HoldPageFrame(shell.GameTicks);
        }
        if (held && hideOverlay)
            overlay.Visible = true;
        vp.GameRenderMs = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        ctx.BindFramebuffer(FramebufferTarget.Framebuffer, vp.Fbo);
        shell.DrawViewportOverlays(cam);   // grid, selection outline, opaque alpha
        _engine.EditorGameDrawCalls = GLStats.DrawCalls;

        // ── 2. the editor, into the window (or the live host's target) ──
        Gfx.DefaultFramebuffer = outer;
        Gfx.WindowWidth = size.X;
        Gfx.WindowHeight = size.Y;
        Gfx.FramebufferWidth = fb.X;
        Gfx.FramebufferHeight = fb.Y;
        ctx.BindFramebuffer(FramebufferTarget.Framebuffer, outer);
        ctx.Viewport(0, 0, (uint)fb.X, (uint)fb.Y);
        ctx.Disable(EnableCap.ScissorTest);
        var bg = EditorTheme.Background;
        ctx.ClearColor(bg.X, bg.Y, bg.Z, 1f);
        ctx.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        _engine.EditorImGuiBegin(delta, size, dpr);
        long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
        UI.Origin = new Vector2(vp.ImageRect.X, vp.ImageRect.Y);   // a sketch's UI panels sit inside the viewport
        UI.Render(ls.X, ls.Y);
        UI.Origin = Vector2.Zero;
        shell.DrawUi(size.X, size.Y);   // (compile errors live in the Console and the top bar, not over the panels)
        shell.UiBuildMs = System.Diagnostics.Stopwatch.GetElapsedTime(t1).TotalMilliseconds;

        // pointer / keyboard ownership for the NEXT update tick (gameplay and the game's own UI read these)
        InputManager.UiWantsMouse = !InputManager.RouteMouse || BdvEngine.Gui.Root.AnyWantsPointer;
        BdvEngine.Gui.Root.AnyWantsPointer = false;
        InputManager.UiWantsKeyboard = !InputManager.RouteKeyboard || BdvEngine.Gui.Root.AnyWantsKeyboard;
        BdvEngine.Gui.Root.AnyWantsKeyboard = false;
        _engine.EditorImGuiEnd();
        Shader.InvalidateCurrentProgram();   // [perf] ImGui binds its own program
        _engine.EditorAfterImGui();
        _engine.EditorFlushSharedSurface();   // the host's window reads the shared surface from another context
        return true;
    }

    public void ConfigureFonts() => EditorTheme.ConfigureIo(EditorTheme.InitialPixelRatio(_engine));

    public void Shutdown()
    {
        try
        {
            _shell?.Shutdown();
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] shutdown: {e.Message}"); }
    }

    public IEditorHostWindow? HostWindow() => EditorHostLink.Create();

    public Func<string, IDictionary<string, string>, string>? Rpc()
        => _shell == null ? null : (cmd, q) => _shell.Api.Handle(cmd, q);

    public void DrawSceneEditor(World world, int width, int height) => _sceneEditor?.Draw(world, width, height);

    public bool IsManipulating => _sceneEditor?.IsManipulating ?? false;

    public bool Visible => _sceneEditor?.Visible == true;
}

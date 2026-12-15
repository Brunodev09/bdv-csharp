using System.Numerics;
using System.Text.Json.Nodes;
using ImGuiNET;
using Silk.NET.OpenGL;

namespace BdvEngine.Editor;

public readonly record struct RectF(float X, float Y, float W, float H)
{
    public bool Contains(Vector2 p) => p.X >= X && p.Y >= Y && p.X < X + W && p.Y < Y + H;
    public Vector2 Min => new(X, Y);
    public Vector2 Max => new(X + W, Y + H);
}

/// <summary>A tool that takes over the viewport's left clicks for a while (the Elements view's "pick an element"): while
/// <see cref="EditorViewport.Tool"/> is set the game gets no mouse input, <see cref="Hover"/> gets the point under the mouse
/// every frame (null when the mouse is elsewhere) and a click goes to <see cref="Click"/> instead of picking. Points are
/// logical viewport pixels from the picture's top-left corner — a web page's CSS pixels. Escape ends the tool.</summary>
public interface IViewportTool
{
    /// <summary>One line shown over the viewport while the tool is on ("Click an element to inspect it").</summary>
    string Hint
    {
        get;
    }
    void Hover(Vector2? point);
    /// <summary>A left click at <paramref name="point"/>. Return true to keep the tool on, false to end it.</summary>
    bool Click(Vector2 point, bool shift, bool ctrl);
    /// <summary>The tool was ended (Escape, another tool, the panel closed it).</summary>
    void Ended()
    {
    }
}

/// <summary>
/// The Viewport panel: the game renders into this panel's texture at the panel's exact size (so the game's own HUD,
/// UI and mouse coordinates are correct), seen through the game's camera or the editor's free camera. Owns picking,
/// gizmos, the grid and selection outline, the editor camera, and who gets the mouse/keyboard (game or editor).
/// </summary>
/// <summary>How the viewport draws the world: as the game does, unlit (fullbright, no fog/shadows/post — for dark
/// levels), or as wireframe.</summary>
public enum ViewShading
{
    Lit, Unlit, Wireframe
}

public sealed class EditorViewport : IDisposable
{
    /// <summary>Viewport shading (View > Shading, F4). Editor-only: the game's environment is restored after the draw.</summary>
    public ViewShading Shading { get; set; } = ViewShading.Lit;
    /// <summary>The ground point of the last click in the viewport (commands like "spawn here" use it).</summary>
    public Vector3? LastGroundPoint
    {
        get; private set;
    }

    private readonly EditorShell _s;
    private GfxContext Gl => Gfx.Ctx;   // [wave 3 editor] backend-neutral (GL: the same calls)
    public Gizmo Gizmo
    {
        get;
    }
    private readonly EditorOverlays _overlays = new();
    /// <summary>The viewport's GPU overlays (grid, selection outline) — the three.js bridge outlines its selection with them.</summary>
    internal EditorOverlays GpuOverlays => _overlays;

    // ── render target ──
    public uint Fbo
    {
        get; private set;
    }
    public uint ColorTex
    {
        get; private set;
    }
    private uint _depthRb;
    public int FbW
    {
        get; private set;
    }
    public int FbH
    {
        get; private set;
    }
    public (int X, int Y) LogicalSize { get; private set; } = (1280, 720);
    private (int X, int Y) _lastGameSize;
    public double GameRenderMs;

    // ── layout / input ──
    public RectF ImageRect
    {
        get; private set;
    }
    public bool Hovered
    {
        get; private set;
    }
    public bool Focused
    {
        get; private set;
    }
    /// <summary>A mouse button went down in the viewport and is still held (camera drags continue outside it).</summary>
    public bool Dragging
    {
        get; private set;
    }
    public bool GameHasMouse
    {
        get; private set;
    }
    public bool GameHasKeyboard
    {
        get; private set;
    }
    private bool _gameMouseCapture;   // a button went down inside the viewport while the game had the mouse
    private bool _keyboardToGame;     // the viewport was clicked in game-input mode

    // ── cameras ──
    public bool UsingGameCamera { get; private set; } = true;
    public Camera EditorCamera { get; } = new();
    public Vector3 Target = Vector3.Zero;
    public float Yaw = 0.8f, Pitch = -0.6f, Distance = 12f;
    public bool TopDown
    {
        get; private set;
    }
    private bool _camInit;
    private bool _flying;
    public bool FrameOnRestore;

    // ── click picking ──
    private Vector2 _pressPos;
    private bool _pressed;
    private SimObject? _lastPickHit;

    public EditorViewport(EditorShell s)
    {
        _s = s;
        Gizmo = new Gizmo(s);
    }

    /// <summary>The camera the viewport renders through.</summary>
    public Camera ActiveCamera => UsingGameCamera ? _s.World.Camera : EditorCamera;

    /// <summary>In game-input mode the game gets the viewport's mouse/keyboard (game camera + playing).</summary>
    public bool GameInputMode => UsingGameCamera && _s.Playing && _s.PlayState != EditorPlayState.Edit && !_editorSelectMode && _tool == null && !SelectOnly;
    private bool _editorSelectMode;
    /// <summary>The viewport's Select toggle (clicks pick instead of going to the game) — what <c>Select</c> / <c>Game input</c>
    /// in the toolbar switches; also settable over HTTP (<c>/editor/three/select</c> pickers set it).</summary>
    public bool SelectMode
    {
        get => _editorSelectMode; set
        {
            _editorSelectMode = value;
            _s.SaveStateSoon();
        }
    }
    /// <summary>A panel asks for picking clicks without changing the user's Select toggle (web pages: the bridge's own pick).</summary>
    public bool SelectOnly;

    private IViewportTool? _tool;
    /// <summary>The click tool in use (see <see cref="IViewportTool"/>), null for none. Setting another ends the previous one.</summary>
    public IViewportTool? Tool
    {
        get => _tool;
        set
        {
            if (ReferenceEquals(_tool, value))
                return;
            var old = _tool;
            _tool = value;
            if (old != null)
            {
                try
                {
                    old.Hover(null);
                    old.Ended();
                }
                catch (Exception e) { Console.Error.WriteLine($"[editor] tool: {e.Message}"); }
            }
        }
    }

    /// <summary>Extra drawing over the viewport picture each frame (ImGui draw list of the Viewport window, the picture's
    /// screen rectangle): highlights of feature panels (Elements' box model, the three.js bridge's labels). Cleared with the
    /// shell (every run builds its own).</summary>
    public readonly List<Action<ImDrawListPtr, RectF>> Overlays = new();
    /// <summary>[wyrdmark-editor] Bring the Viewport tab to the front next frame (it shares its dock with World Map and Gallery).</summary>
    public bool FocusRequested;

    internal void OnActivate()
    {
    }
    internal void OnDeactivate()
    {
        GameHasMouse = GameHasKeyboard = false;
        _gameMouseCapture = _keyboardToGame = false;
    }

    internal void ReleaseGameInputQuiet()
    {
        _keyboardToGame = false;
        _gameMouseCapture = false;
        GameHasMouse = GameHasKeyboard = false;
    }

    public void ReleaseGameInput()
    {
        _keyboardToGame = false;
        _gameMouseCapture = false;
        _s.Notify("Mouse released — click the viewport to give it back to the game");
    }

    // ═════════════════════════════════════════════════════════════════════
    //  render target
    // ═════════════════════════════════════════════════════════════════════

    /// <summary>(Re)create the colour texture + depth buffer at the panel's size. Returns true when the game's
    /// viewport size changed (the engine then calls <see cref="Game.OnResize"/>).</summary>
    internal bool EnsureTarget(int w, int h, int fbw, int fbh)
    {
        bool sizeChanged = _lastGameSize != (w, h);
        _lastGameSize = (w, h);
        if (Fbo != 0 && fbw == FbW && fbh == FbH)
            return sizeChanged;
        var gl = Gl;
        if (Fbo != 0)
        {
            gl.DeleteFramebuffer(Fbo);
            gl.DeleteTexture(ColorTex);
            gl.DeleteRenderbuffer(_depthRb);
        }
        FbW = fbw;
        FbH = fbh;
        ColorTex = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, ColorTex);
        unsafe
        {
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)fbw, (uint)fbh, 0, PixelFormat.Rgba, PixelType.UnsignedByte, null);
        }
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        _depthRb = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _depthRb);
        gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.Depth24Stencil8, (uint)fbw, (uint)fbh);
        Fbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
        gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, ColorTex, 0);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, RenderbufferTarget.Renderbuffer, _depthRb);
        var status = gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete)
            Console.Error.WriteLine($"[editor] viewport framebuffer incomplete: {status}");
        gl.BindTexture(TextureTarget.Texture2D, 0);
        return true;
    }

    // ── a web page's last picture, held while the game is paused ──
    // A page draws only in its own frames (requestAnimationFrame, the DOM paint after them): with the game paused nothing
    // would be drawn into the viewport, so the picture of the last frame that ran is kept and shown again (Chrome keeps a
    // canvas's last frame on screen the same way). One colour copy per drawn frame, web projects only.
    private uint _heldFbo, _heldTex;
    private int _heldW, _heldH;
    private long _heldTicks = -1;

    /// <summary>The page's picture of game tick <paramref name="ticks"/> is held (and the target has not been resized since).</summary>
    internal bool HoldsPageFrame(long ticks) => _heldFbo != 0 && _heldTicks == ticks && _heldW == FbW && _heldH == FbH;

    /// <summary>Copy the viewport's colour (the page just drawn, before the editor's overlays) into the held picture.</summary>
    internal void HoldPageFrame(long ticks)
    {
        var gl = Gl;
        if (_heldFbo == 0 || _heldW != FbW || _heldH != FbH)
        {
            if (_heldFbo != 0)
            {
                gl.DeleteFramebuffer(_heldFbo);
                gl.DeleteTexture(_heldTex);
            }
            _heldW = FbW;
            _heldH = FbH;
            _heldTex = gl.GenTexture();
            gl.BindTexture(TextureTarget.Texture2D, _heldTex);
            unsafe
            {
                gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)FbW, (uint)FbH, 0, PixelFormat.Rgba, PixelType.UnsignedByte, null);
            }
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            gl.BindTexture(TextureTarget.Texture2D, 0);
            _heldFbo = gl.GenFramebuffer();
            gl.BindFramebuffer(FramebufferTarget.Framebuffer, _heldFbo);
            gl.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, _heldTex, 0);
        }
        CopyColor(Fbo, _heldFbo);
        _heldTicks = ticks;
    }

    /// <summary>Draw the held picture into the viewport (in place of a page frame that did not run).</summary>
    internal void ShowHeldPageFrame()
    {
        CopyColor(_heldFbo, Fbo);
        // the depth the overlays test against: cleared (the outline and gizmo draw over the picture)
        var gl = Gl;
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
        gl.Viewport(0, 0, (uint)FbW, (uint)FbH);
        gl.DepthMask(true);
        gl.Clear(ClearBufferMask.DepthBufferBit);
    }

    private void CopyColor(uint from, uint to)
    {
        var gl = Gl;
        gl.BindFramebuffer(FramebufferTarget.ReadFramebuffer, from);
        gl.BindFramebuffer(FramebufferTarget.DrawFramebuffer, to);
        gl.Disable(EnableCap.ScissorTest);
        gl.BlitFramebuffer(0, 0, FbW, FbH, 0, 0, FbW, FbH, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, to);
    }

    /// <summary>Around the game's draw: the shading override (restored by Dispose).</summary>
    internal IDisposable? BeginShading()
    {
        if (Shading == ViewShading.Lit)
            return null;
        return new ShadingScope(_s.World.Environment, Shading, Gl);
    }

    private sealed class ShadingScope : IDisposable
    {
        private readonly WorldEnvironment _env;
        private readonly GfxContext _gl;
        private readonly ViewShading _mode;
        private readonly Vector3 _ambient, _sun;
        private readonly Vector3? _ground;
        private readonly AmbientCube? _cube;
        private readonly bool _fog, _shadows, _post;
        public ShadingScope(WorldEnvironment env, ViewShading mode, GfxContext gl)
        {
            _env = env;
            _gl = gl;
            _mode = mode;
            _ambient = env.Ambient;
            _ground = env.AmbientGround;
            _cube = env.AmbientCube;
            _sun = env.Sun.Color;
            _fog = env.Fog.Enabled;
            _shadows = env.Shadows.Enabled;
            _post = env.PostFx.Enabled;
            env.Fog.Enabled = false;
            env.Shadows.Enabled = false;
            env.PostFx.Enabled = false;
            if (mode == ViewShading.Unlit)
            {
                env.Ambient = new Vector3(0.95f);
                env.AmbientGround = null;
                env.AmbientCube = null;
                env.Sun.Color = new Vector3(0.35f);
            }
            else
                gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Line);
        }
        public void Dispose()
        {
            if (_mode == ViewShading.Wireframe)
                _gl.PolygonMode(TriangleFace.FrontAndBack, PolygonMode.Fill);
            _env.Ambient = _ambient;
            _env.AmbientGround = _ground;
            _env.AmbientCube = _cube;
            _env.Sun.Color = _sun;
            _env.Fog.Enabled = _fog;
            _env.Shadows.Enabled = _shadows;
            _env.PostFx.Enabled = _post;
        }
    }

    /// <summary>After the game rendered: grid, selection outline, opaque alpha.</summary>
    internal void DrawOverlays(Camera cam)
    {
        try
        {
            var (w, h) = LogicalSize;
            bool postFx = _s.World.Environment.PostFx.Enabled;
            if (_s.Settings.ShowGrid && !UsingGameCamera)
                _overlays.DrawGrid(cam, Target, Distance, FbW, FbH, depthAware: !postFx);
            _s.WorldTools.DrawGpu(_overlays, cam, w, h, FbW, FbH, depthAware: !postFx);   // [wyrdmark-editor] world debug lines
            _s.Three?.DrawOutline(_overlays, Fbo, FbW, FbH, (w, h));
            var sel = _s.Selected;
            if (sel != null && _s.Settings.ShowOutline && NodePaths.IsInScene(_s.World, sel) && NodePaths.IsShown(sel))
                _overlays.DrawOutline(sel, _s.SelectedInstance, cam, w, h, FbW, FbH, Fbo, EditorTheme.Selection, 2.2f * FbW / Math.Max(1f, w));
            if (_s.Settings.ShowOutline && _s.Selection.Count > 1)
                foreach (var other in _s.Selection.Take(64))
                    if (!ReferenceEquals(other, sel) && NodePaths.IsInScene(_s.World, other) && NodePaths.IsShown(other))
                        _overlays.DrawOutline(other, -1, cam, w, h, FbW, FbH, Fbo, EditorTheme.WithAlpha(EditorTheme.Selection, 0.6f), 1.6f * FbW / Math.Max(1f, w));
            Gl.BindFramebuffer(FramebufferTarget.Framebuffer, Fbo);
            _overlays.MakeOpaque(FbW, FbH);
            Gl.Disable(EnableCap.Blend);
            Gl.Enable(EnableCap.Blend);
            Gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha);
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] overlays: {e.Message}"); }
    }

    // ═════════════════════════════════════════════════════════════════════
    //  input routing (applied at the start of the next update)
    // ═════════════════════════════════════════════════════════════════════

    internal void ApplyRouting()
    {
        InputManager.Routed = true;
        InputManager.RouteOrigin = new Vector2(ImageRect.X, ImageRect.Y);
        // [console] input injected by an eval / tools/bdv input reaches the game whatever has the editor's focus
        bool virt = InputManager.VirtualActive && GameInputMode;
        InputManager.RouteMouse = GameHasMouse || virt;
        InputManager.RouteKeyboard = GameHasKeyboard || virt;
    }

    private void ComputeOwnership()
    {
        var io = ImGui.GetIO();
        bool mouseDownAny = ImGui.IsMouseDown(ImGuiMouseButton.Left) || ImGui.IsMouseDown(ImGuiMouseButton.Right) || ImGui.IsMouseDown(ImGuiMouseButton.Middle);
        if (!GameInputMode)
        {
            _gameMouseCapture = false;
            _keyboardToGame = false;
            GameHasMouse = GameHasKeyboard = false;
            return;
        }
        bool altPick = io.KeyAlt;
        if (Hovered && !altPick && (ImGui.IsMouseClicked(ImGuiMouseButton.Left) || ImGui.IsMouseClicked(ImGuiMouseButton.Right) || ImGui.IsMouseClicked(ImGuiMouseButton.Middle)))
        {
            _gameMouseCapture = true;
            _keyboardToGame = true;
        }
        if (!mouseDownAny)
            _gameMouseCapture = false;
        // a click on another panel takes the keyboard back
        if (!Hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !InputManager.CursorLocked)
            _keyboardToGame = false;
        GameHasMouse = InputManager.CursorLocked || (Hovered && !altPick) || _gameMouseCapture;
        GameHasKeyboard = InputManager.CursorLocked || (_keyboardToGame && !io.WantTextInput);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  panel
    // ═════════════════════════════════════════════════════════════════════

    internal void Draw()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(0, 0));
        ImGui.SetNextWindowSize(new Vector2(960, 600), ImGuiCond.FirstUseEver);
        if (FocusRequested)
        {
            FocusRequested = false;
            ImGui.SetNextWindowFocus();
        }   // [wyrdmark-editor] /editor/focus?panel=viewport
        bool vis = ImGui.Begin(DockLayout.Viewport, ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoCollapse);
        ImGui.PopStyleVar();
        if (!vis)
        {
            Hovered = Focused = false;
            ImGui.End();
            ComputeOwnership();
            return;
        }

        DrawToolbar();
        var avail = ImGui.GetContentRegionAvail();
        int w = Math.Max(16, (int)avail.X), h = Math.Max(16, (int)avail.Y);
        LogicalSize = (w, h);
        var pos = ImGui.GetCursorScreenPos();
        ImageRect = new RectF(pos.X, pos.Y, w, h);
        if (ColorTex != 0)
            ImGui.Image((IntPtr)ColorTex, new Vector2(w, h), new Vector2(0, 1), new Vector2(1, 0));
        else
            ImGui.Dummy(new Vector2(w, h));
        ImGui.SetCursorScreenPos(pos);
        ImGui.InvisibleButton("##viewport_input", new Vector2(w, h), ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight | ImGuiButtonFlags.MouseButtonMiddle);
        Hovered = ImGui.IsItemHovered();
        Dragging = ImGui.IsItemActive();
        Focused = ImGui.IsWindowFocused();
        DropTarget();

        ComputeOwnership();
        bool editorInput = !GameHasMouse;
        var cam = ActiveCamera;
        if (_tool != null)
        {
            ToolInput();
            editorInput = false;
        }
        bool gizmoBusy = _s.Three is { Active: true } tb
            ? tb.UpdateGizmo(Gizmo, ImageRect, Hovered && _tool == null, editorInput)   // a web page: through the page's camera
            : Gizmo.Update(_s.Selected, cam, ImageRect.Min, w, h, Hovered && _tool == null, editorInput);
        if (editorInput)
            HandleMouse(gizmoBusy);
        else
            _boxing = false;
        DrawBox();
        DrawLabels(cam);
        {
            var wdl = ImGui.GetWindowDrawList();
            wdl.PushClipRect(ImageRect.Min, ImageRect.Max, true);
            _s.WorldTools.DrawLabels(wdl, ImageRect, cam, LogicalSize);
            wdl.PopClipRect();
        }   // [wyrdmark-editor]
        if (Overlays.Count > 0)
        {
            var dl = ImGui.GetWindowDrawList();
            dl.PushClipRect(ImageRect.Min, ImageRect.Max, true);
            foreach (var o in Overlays.ToArray())
                try
                {
                    o(dl, ImageRect);
                }
                catch (Exception e) { Console.Error.WriteLine($"[editor] viewport overlay: {e.Message}"); }
            dl.PopClipRect();
        }
        DrawOverlayHud();
        ImGui.End();
    }

    /// <summary>The click tool's input (see <see cref="IViewportTool"/>): hover, click, Escape; its hint over the picture.</summary>
    private void ToolInput()
    {
        var tool = _tool!;
        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        try
        {
            tool.Hover(Hovered ? mouse - ImageRect.Min : null);
            if (Hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left))
            {
                _pressed = true;
                _pressPos = mouse;
            }
            if (_pressed && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
            {
                _pressed = false;
                if (Vector2.Distance(mouse, _pressPos) < 6f && ReferenceEquals(_tool, tool) && !tool.Click(mouse - ImageRect.Min, io.KeyShift, io.KeyCtrl || io.KeySuper))
                    Tool = null;
            }
            if (ReferenceEquals(_tool, tool) && ImGui.IsKeyPressed(ImGuiKey.Escape, false) && !io.WantTextInput)
                Tool = null;
        }
        catch (Exception e) { Console.Error.WriteLine($"[editor] tool: {e.Message}"); Tool = null; }
        if (_tool == null)
            return;
        var dl = ImGui.GetWindowDrawList();
        var hint = _tool.Hint + "   (Esc: stop)";
        var sz = ImGui.CalcTextSize(hint);
        var p = new Vector2(ImageRect.X + (ImageRect.W - sz.X) * 0.5f, ImageRect.Y + 8);
        dl.AddRectFilled(p - new Vector2(8, 4), p + sz + new Vector2(8, 4), EditorTheme.U32(new Vector4(0.06f, 0.07f, 0.09f, 0.85f)), 4);
        dl.AddText(p, EditorTheme.U32(EditorTheme.Accent), hint);
    }

    private void DrawToolbar()
    {
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(4, 4));
        ImGui.SetCursorPos(ImGui.GetCursorPos() + new Vector2(6, 4));
        // a web page draws its own 3D (three.js): the viewport always shows it through the page's cameras — no editor camera,
        // grid, HUD or shading; picking and gizmos go through the page's camera (the three bridge)
        bool web = _s.Three is { Active: true };
        if (web)
        {
            if (UsingGameCamera == false)
                UsingGameCamera = true;
            EditorTheme.Dim($"{Icons.Camera} the page's camera");
            EditorTheme.Tooltip("A web page renders its own three.js scenes: picks, outlines and gizmos go through the camera it renders with");
            ImGui.SameLine(0, 12);
        }
        else
        {
            if (EditorTheme.Toggle(UsingGameCamera ? $"{Icons.Camera} Game camera" : $"{Icons.Camera} Editor camera", !UsingGameCamera,
                    "C — switch between the game's camera and the editor's free camera (orbit RMB, pan MMB/Shift+RMB, zoom wheel, fly RMB+WASD)"))
                ToggleCamera();
            ImGui.SameLine();
            if (EditorTheme.Toggle("Top", TopDown, "T — top-down orthographic editor camera (battlemap view)"))
                ToggleTopDown();
            ImGui.SameLine(0, 12);
        }
        if (EditorTheme.Toggle(Icons.Target, Gizmo.Mode == GizmoMode.None, "Q — select only"))
            Gizmo.Mode = GizmoMode.None;
        ImGui.SameLine();
        if (EditorTheme.Toggle(Icons.Move, Gizmo.Mode == GizmoMode.Translate, "W — move"))
            Gizmo.Mode = GizmoMode.Translate;
        ImGui.SameLine();
        if (EditorTheme.Toggle(Icons.Rotate, Gizmo.Mode == GizmoMode.Rotate, "E — rotate"))
            Gizmo.Mode = GizmoMode.Rotate;
        ImGui.SameLine();
        if (EditorTheme.Toggle(Icons.Scale, Gizmo.Mode == GizmoMode.Scale, "R — scale"))
            Gizmo.Mode = GizmoMode.Scale;
        ImGui.SameLine();
        if (EditorTheme.Toggle(Gizmo.Local ? $"{Icons.Local} Local" : $"{Icons.World} World", false, "X — gizmo axes in local or world space"))
            Gizmo.Local = !Gizmo.Local;
        ImGui.SameLine();
        if (EditorTheme.Toggle($"{Icons.Snap} Snap", _s.Settings.SnapByDefault,
                $"Snapping: move {_s.Settings.SnapMove} m, rotate {_s.Settings.SnapRotateDeg}°, scale {_s.Settings.SnapScale}. Hold Ctrl while dragging to invert. Steps: Edit > Preferences"))
            _s.Settings.SnapByDefault = !_s.Settings.SnapByDefault;
        if (!web)
        {
            ImGui.SameLine();
            if (EditorTheme.Toggle("Surface", _s.Settings.SnapToSurface, "Snap to surface: moving with the centre/plane handles lands the node on what is under the mouse (Shift inverts). End drops the selection to the ground."))
                _s.Settings.SnapToSurface = !_s.Settings.SnapToSurface;
            ImGui.SameLine(0, 12);
            if (EditorTheme.Toggle(Icons.Grid, _s.Settings.ShowGrid, "G — grid (editor camera)"))
                _s.Settings.ShowGrid = !_s.Settings.ShowGrid;
            ImGui.SameLine();
            bool hud = UsingGameCamera ? _s.Settings.HudInGameCamera : _s.Settings.HudInEditorCamera;
            if (EditorTheme.Toggle("HUD", hud, "Draw the game's HUD (OnHud) in this camera"))
            {
                if (UsingGameCamera)
                    _s.Settings.HudInGameCamera = !hud;
                else
                    _s.Settings.HudInEditorCamera = !hud;
            }
        }
        ImGui.SameLine();
        if (EditorTheme.Toggle("Outline", _s.Settings.ShowOutline, "Selection outline"))
            _s.Settings.ShowOutline = !_s.Settings.ShowOutline;
        if (!web && _s.WorldTools.Overlays.Count > 0)
        {
            ImGui.SameLine();
            _s.WorldTools.ToolbarMenu();
        }   // [wyrdmark-editor] world debug overlays
        if (!web)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(92);
            if (ImGui.BeginCombo("##shading", Shading.ToString()))
            {
                foreach (var m in Enum.GetValues<ViewShading>())
                if (ImGui.Selectable(m.ToString(), m == Shading))
                {
                    Shading = m;
                    _s.SaveStateSoon();
                }
                ImGui.EndCombo();
            }
            EditorTheme.Tooltip("Shading (F4): Lit as the game draws it · Unlit = fullbright, no fog/shadows/post (dark levels) · Wireframe");
        }
        if (UsingGameCamera && _s.Playing && _s.PlayState != EditorPlayState.Edit)
        {
            ImGui.SameLine(0, 12);
            if (EditorTheme.Toggle(_editorSelectMode ? "Select" : "Game input", !_editorSelectMode,
                    _editorSelectMode ? "Clicks pick nodes (the game gets no input). Click to give input back to the game."
                                      : "The game gets the mouse while hovered and the keyboard after a click. Alt+click picks. F1 frees a captured mouse. Click to pick instead."))
                _editorSelectMode = !_editorSelectMode;
        }
        // right side: size readout
        var (lw, lh) = LogicalSize;
        var txt = web ? $"page {lw}×{lh} px" : $"{lw}×{lh}";
        float x = ImGui.GetWindowWidth() - ImGui.CalcTextSize(txt).X - 10;
        ImGui.SameLine(MathF.Max(ImGui.GetCursorPosX(), x));
        EditorTheme.Dim(txt);
        ImGui.PopStyleVar();
        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + 2);
    }

    /// <summary>Clicks pick (first click: the entity root, again: one level deeper toward the mesh; Ctrl/Cmd+click: the
    /// exact mesh). Drags with RMB/MMB/Alt+LMB move the editor camera.</summary>
    private void HandleMouse(bool gizmoBusy)
    {
        var io = ImGui.GetIO();
        var mouse = io.MousePos;
        if (Hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !gizmoBusy && !io.KeyAlt)
        {
            _pressed = true;
            _pressPos = mouse;
        }
        if (Hovered && ImGui.IsMouseClicked(ImGuiMouseButton.Left) && io.KeyAlt && GameInputMode)
        {
            _pressed = true;
            _pressPos = mouse;
        }
        if (_pressed && !Gizmo.Dragging && ImGui.IsMouseDown(ImGuiMouseButton.Left) && Vector2.Distance(mouse, _pressPos) >= 6f && !io.KeyAlt && _s.Three is not { Active: true })
            _boxing = true;
        if (_pressed && ImGui.IsMouseReleased(ImGuiMouseButton.Left))
        {
            _pressed = false;
            if (_boxing)
            {
                _boxing = false;
                BoxSelect(_pressPos, mouse, io.KeyShift || io.KeyCtrl || io.KeySuper);
            }
            else if (Vector2.Distance(mouse, _pressPos) < 5f && !Gizmo.Dragging)
            {
                LastGroundPoint = GroundAt(mouse - ImageRect.Min, null);
                PickAt(mouse - ImageRect.Min, io.KeyCtrl || io.KeySuper, additive: io.KeyShift);
            }
        }
        if (!UsingGameCamera && (Hovered || Dragging))
            CameraMouse(io);
        else if (!UsingGameCamera && _flying && !ImGui.IsMouseDown(ImGuiMouseButton.Right))
            _flying = false;
    }

    /// <summary>Pick at a viewport pixel (logical, top-left origin). Returns the selected node. <paramref name="exact"/>:
    /// the mesh itself, not its entity root; <paramref name="additive"/>: toggle it in the multi-selection.</summary>
    public SimObject? PickAt(Vector2 px, bool exact = false, bool additive = false)
    {
        // a web page: pick its three.js objects through the page's own render camera (the bridge selects them)
        if (_s.Three is { Active: true } tb)
        {
            tb.ClickAt(px, exact, additive);
            return null;
        }
        var (w, h) = LogicalSize;
        var ray = ActiveCamera.ScreenRay(px.X, px.Y, w, h);
        var hit = Picking.Pick(_s.World, ray, overlay: true);
        if (hit == null)
        {
            if (!additive)
                _s.Select(null);
            _lastPickHit = null;
            return null;
        }
        if (additive)
        {
            var add = exact ? hit.Value.Node : _s.Model.PickRoot(hit.Value.Node);
            _s.Select(add, additive: true);
            _lastPickHit = hit.Value.Node;
            return add;
        }
        var node = hit.Value.Node;
        SimObject target;
        if (exact)
            target = node;
        else
        {
            var root = _s.Model.PickRoot(node);
            target = root;
            // clicking the same thing again drills one level down toward the mesh
            if (ReferenceEquals(_lastPickHit, node) && _s.Selected != null && (ReferenceEquals(_s.Selected, node) || NodePaths.IsAncestorOf(_s.Selected, node)))
            {
                if (ReferenceEquals(_s.Selected, node))
                    target = root;
                else
                {
                    var n = node;
                    while (n.Parent != null && !ReferenceEquals(n.Parent, _s.Selected))
                        n = n.Parent;
                    target = n;
                }
            }
        }
        _lastPickHit = node;
        int inst = ReferenceEquals(target, node) ? hit.Value.Instance : -1;
        _s.Select(target, inst);
        if (hit.Value.Instance >= 0 && inst < 0 && ReferenceEquals(target, node))
            inst = hit.Value.Instance;
        return target;
    }

    // ── box select ──
    private bool _boxing;

    private void DrawBox()
    {
        if (!_boxing)
            return;
        var dl = ImGui.GetWindowDrawList();
        var a = _pressPos;
        var b = ImGui.GetIO().MousePos;
        var mn = Vector2.Min(a, b);
        var mx = Vector2.Max(a, b);
        dl.AddRectFilled(mn, mx, EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.Selection, 0.12f)));
        dl.AddRect(mn, mx, EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.Selection, 0.8f)), 0, ImDrawFlags.None, 1.2f);
    }

    /// <summary>Select every pickable entity whose bounds' centre falls inside the screen rectangle.</summary>
    public int BoxSelect(Vector2 a, Vector2 b, bool additive)
    {
        var (w, h) = LogicalSize;
        var cam = ActiveCamera;
        var mn = Vector2.Min(a, b) - ImageRect.Min;
        var mx = Vector2.Max(a, b) - ImageRect.Min;
        var found = new List<SimObject>();
        var seen = new HashSet<SimObject>(ReferenceEqualityComparer.Instance);
        var scope = _s.Model.EditedSceneRoot(_s.World) ?? _s.World.Scene.Root;
        foreach (var n in scope.Descendants())
        {
            if (!NodePaths.IsShown(n) || n.Components.Count == 0)
                continue;
            if (!n.Components.Any(c => c is MeshComponent or SkinnedMeshComponent or LodComponent or BillboardComponent or InstancedMeshComponent or LightComponent))
                continue;
            var root = _s.Model.PickRoot(n);
            if (!seen.Add(root))
                continue;
            Vector3 c = Picking.SubtreeBounds(root, out var bmn, out var bmx) ? (bmn + bmx) * 0.5f : root.WorldMatrix.Translation;
            var sp = cam.WorldToScreen(c, w, h, out bool front);
            if (front && sp.X >= mn.X && sp.Y >= mn.Y && sp.X <= mx.X && sp.Y <= mx.Y)
                found.Add(root);
            if (found.Count >= 2000)
                break;
        }
        if (found.Count == 0 && !additive)
        {
            _s.Select(null);
            return 0;
        }
        _s.SelectMany(found, additive);
        _s.Notify($"Selected {_s.Selection.Count} node(s)");
        return found.Count;
    }

    // ── ground points ──

    /// <summary>The world point under a viewport pixel: the first surface not in <paramref name="exclude"/>, else the y=0 plane.</summary>
    public Vector3? GroundAt(Vector2 px, IReadOnlyCollection<SimObject>? exclude)
    {
        var (w, h) = LogicalSize;
        var ray = ActiveCamera.ScreenRay(px.X, px.Y, w, h);
        var hit = Picking.Pick(_s.World, ray, overlay: false, exclude: exclude);
        if (hit != null)
            return hit.Value.Point;
        if (MathF.Abs(ray.Direction.Y) > 1e-5f)
        {
            float t = -ray.Origin.Y / ray.Direction.Y;
            if (t > 0)
                return ray.At(t);
        }
        return null;
    }

    /// <summary>The ground point under the viewport's centre.</summary>
    public Vector3? CenterGroundPoint() => GroundAt(new Vector2(LogicalSize.X * 0.5f, LogicalSize.Y * 0.5f), null);

    // ── drag a scene / prefab / model from the Files panel into the viewport ──
    private void DropTarget()
    {
        if (!ImGui.BeginDragDropTarget())
            return;
        var payload = ImGui.AcceptDragDropPayload(FilesPanel.DragPayload);
        unsafe
        {
            if (payload.NativePtr != null && _s.Files.DraggedPath is { } path)
            {
                var px = ImGui.GetIO().MousePos - ImageRect.Min;
                var at = GroundAt(px, null);
                var parent = _s.Model.EditedSceneRoot(_s.World) ?? _s.World.Scene.Root;
                _s.InstanceAt(path, parent, at);
            }
        }
        ImGui.EndDragDropTarget();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  editor camera
    // ═════════════════════════════════════════════════════════════════════

    public void ToggleCamera()
    {
        if (UsingGameCamera)
        {
            if (!_camInit)
                InitFromGameCamera();
            UsingGameCamera = false;
            ApplyEditorCamera();
        }
        else
            UsingGameCamera = true;
        _s.SaveStateSoon();
    }

    public void UseEditorCamera()
    {
        if (UsingGameCamera)
            ToggleCamera();
    }

    public void UseGameCamera()
    {
        UsingGameCamera = true;
    }

    public void ToggleTopDown()
    {
        if (UsingGameCamera)
            ToggleCamera();
        TopDown = !TopDown;
        if (TopDown)
            Pitch = -MathF.PI / 2 + 0.0005f;
        else
            Pitch = -0.6f;
        ApplyEditorCamera();
        _s.SaveStateSoon();
    }

    private void InitFromGameCamera()
    {
        var g = _s.World.Camera;
        _camInit = true;
        var dir = g.Target - g.Position;
        float dist = dir.Length();
        if (dist < 1e-3f || !float.IsFinite(dist))
        {
            dir = new Vector3(0, -0.5f, -1);
            dist = 12;
        }
        dir /= dist;
        Target = g.Position + dir * MathF.Max(dist, 2f);
        Distance = MathF.Max(dist, 2f);
        Yaw = MathF.Atan2(-dir.X, -dir.Z);
        Pitch = MathF.Asin(Math.Clamp(dir.Y, -1, 1));
        EditorCamera.FieldOfView = g.Mode == ProjectionMode.Perspective ? g.FieldOfView : 50f * EulerMath.Deg2Rad;
    }

    private Vector3 Forward => new(-MathF.Sin(Yaw) * MathF.Cos(Pitch), MathF.Sin(Pitch), -MathF.Cos(Yaw) * MathF.Cos(Pitch));

    internal void ApplyEditorCamera()
    {
        var c = EditorCamera;
        var fwd = Forward;
        c.Position = Target - fwd * Distance;
        c.Target = Target;
        c.Up = MathF.Abs(fwd.Y) > 0.999f ? new Vector3(-MathF.Sin(Yaw), 0, -MathF.Cos(Yaw)) : Vector3.UnitY;
        var g = _s.World.Camera;
        c.Near = Math.Clamp(Distance * 0.004f, 0.02f, 2f);
        c.Far = MathF.Max(g.Far, Distance * 40f);
        var (w, h) = LogicalSize;
        float aspect = h > 0 ? w / (float)h : 1.6f;
        if (TopDown)
        {
            float hh = Distance * MathF.Tan(c.FieldOfView * 0.5f);
            c.Mode = ProjectionMode.OrthographicView;
            c.OrthoLeft = -hh * aspect;
            c.OrthoRight = hh * aspect;
            c.OrthoBottom = -hh;
            c.OrthoTop = hh;
            c.Near = 0.05f;
            c.Far = MathF.Max(g.Far, Distance * 40f + 500f);
            c.Position = Target - fwd * (Distance + 200f);
        }
        else
        {
            c.Mode = ProjectionMode.Perspective;
            if (c.FieldOfView <= 0.01f)
                c.FieldOfView = 50f * EulerMath.Deg2Rad;
        }
    }

    private void CameraMouse(ImGuiIOPtr io)
    {
        var d = io.MouseDelta;
        bool rmb = ImGui.IsMouseDown(ImGuiMouseButton.Right), mmb = ImGui.IsMouseDown(ImGuiMouseButton.Middle);
        bool altL = io.KeyAlt && ImGui.IsMouseDown(ImGuiMouseButton.Left);
        bool flyKeys = rmb && (ImGui.IsKeyDown(ImGuiKey.W) || ImGui.IsKeyDown(ImGuiKey.A) || ImGui.IsKeyDown(ImGuiKey.S) || ImGui.IsKeyDown(ImGuiKey.D)
                               || ImGui.IsKeyDown(ImGuiKey.Q) || ImGui.IsKeyDown(ImGuiKey.E));
        if (flyKeys)
            _flying = true;
        if (!rmb)
            _flying = false;
        if ((rmb && io.KeyShift) || mmb)
        {
            float scale = Distance * 2f * MathF.Tan(EditorCamera.FieldOfView * 0.5f) / Math.Max(1, LogicalSize.Y);
            var right = Vector3.Normalize(Vector3.Cross(Forward, EditorCamera.Up));
            var up = Vector3.Normalize(Vector3.Cross(right, Forward));
            Target += (-right * d.X + up * d.Y) * scale;
        }
        else if (rmb || altL)
        {
            if (TopDown)
            {
                Yaw -= d.X * 0.006f;
            }
            else if (_flying)
            {
                // look around the eye: keep the camera where it is, move the target
                var eye = Target - Forward * Distance;
                Yaw -= d.X * 0.004f;
                Pitch = Math.Clamp(Pitch - d.Y * 0.004f, -1.55f, 1.55f);
                Target = eye + Forward * Distance;
            }
            else
            {
                Yaw -= d.X * 0.006f;
                Pitch = Math.Clamp(Pitch - d.Y * 0.006f, -1.5705f, 1.5705f);
            }
        }
        if (io.MouseWheel != 0)
        {
            float k = MathF.Pow(0.88f, io.MouseWheel);
            if (_flying)
                _s.Settings.FlySpeed = Math.Clamp(_s.Settings.FlySpeed / k, 0.5f, 500f);
            else
            {
                // zoom toward the cursor point on the target plane
                Distance = Math.Clamp(Distance * k, 0.05f, 50000f);
            }
        }
        ApplyEditorCamera();
    }

    internal void UpdateCamera(float dt)
    {
        if (UsingGameCamera)
            return;
        if (_flying)
        {
            var io = ImGui.GetIO();
            var right = Vector3.Normalize(Vector3.Cross(Forward, Vector3.UnitY));
            var move = Vector3.Zero;
            if (ImGui.IsKeyDown(ImGuiKey.W))
                move += Forward;
            if (ImGui.IsKeyDown(ImGuiKey.S))
                move -= Forward;
            if (ImGui.IsKeyDown(ImGuiKey.D))
                move += right;
            if (ImGui.IsKeyDown(ImGuiKey.A))
                move -= right;
            if (ImGui.IsKeyDown(ImGuiKey.E))
                move += Vector3.UnitY;
            if (ImGui.IsKeyDown(ImGuiKey.Q))
                move -= Vector3.UnitY;
            if (move != Vector3.Zero)
                Target += Vector3.Normalize(move) * _s.Settings.FlySpeed * (io.KeyShift ? 4f : 1f) * MathF.Min(dt, 0.1f);
        }
        ApplyEditorCamera();
    }

    /// <summary>F: aim the editor camera at the selection (switches to the editor camera — the game's own camera
    /// controller would just undo a jump).</summary>
    public void FrameSelected()
    {
        if (_s.Three is { Active: true })
        {
            _s.Notify("A web page is seen through its own camera: the editor can't frame it (the game's code moves its camera)");
            return;
        }
        var sel = _s.Selected;
        Vector3 c;
        float r;
        if (sel != null && Picking.SubtreeBounds(sel, out var mn, out var mx, _s.SelectedInstance))
        {
            c = (mn + mx) * 0.5f;
            r = MathF.Max(0.25f, (mx - mn).Length() * 0.5f);
        }
        else if (sel != null)
        {
            c = sel.WorldMatrix.Translation;
            r = 1.5f;
        }
        else if (_s.InspectedObject != null && ObjectFocus.TryFocus(_s.InspectedObject, out var p))
        {
            c = p;
            r = 3f;
        }
        else
            return;
        FrameOn(c, r);
    }

    /// <summary>The editor camera has a position of its own (restored, or moved this session).</summary>
    public bool HasEditorCameraState => _camInit;

    /// <summary>Frame a whole subtree (a scene) from above at an angle — the edit-mode starting view.</summary>
    public void FrameAll(SimObject root)
    {
        // robust to one huge ground plane: the centre of the drawn nodes, and the radius holding 85% of them
        var pts = new List<Vector3>();
        foreach (var n in root.Descendants())
            if (n.Components.Any(c => c is MeshComponent or SkinnedMeshComponent or LodComponent or InstancedMeshComponent or BillboardComponent))
            {
                pts.Add(n.WorldMatrix.Translation);
                if (pts.Count > 4000)
                    break;
            }
        if (UsingGameCamera)
        {
            if (!_camInit)
                InitFromGameCamera();
            UsingGameCamera = false;
        }
        _camInit = true;
        Yaw = 0.6f;
        Pitch = -0.75f;
        if (pts.Count == 0)
        {
            FrameOn(root.WorldMatrix.Translation, 10f);
            return;
        }
        var c = pts.Aggregate(Vector3.Zero, (a, b) => a + b) / pts.Count;
        var d = pts.Select(p => Vector3.Distance(p, c)).OrderBy(x => x).ToList();
        float r = Math.Clamp(d[(int)(d.Count * 0.85f) - (d.Count > 1 ? 1 : 0)], 2f, 400f);
        FrameOn(c, r);
    }

    public void FrameOn(Vector3 center, float radius)
    {
        if (UsingGameCamera)
        {
            if (!_camInit)
                InitFromGameCamera();
            UsingGameCamera = false;
        }
        Target = center;
        Distance = radius / MathF.Tan(MathF.Max(EditorCamera.FieldOfView, 0.2f) * 0.5f) * 1.2f;
        ApplyEditorCamera();
        _s.SaveStateSoon();
    }

    // ═════════════════════════════════════════════════════════════════════
    //  in-viewport text
    // ═════════════════════════════════════════════════════════════════════

    private void DrawLabels(Camera cam)
    {
        var sel = _s.Selected;
        if (sel == null || !NodePaths.IsInScene(_s.World, sel))
            return;
        var (w, h) = LogicalSize;
        var p = sel.WorldMatrix.Translation;
        if (Picking.SubtreeBounds(sel, out var mn, out var mx, _s.SelectedInstance))
            p = new Vector3((mn.X + mx.X) * 0.5f, mx.Y, (mn.Z + mx.Z) * 0.5f);
        var s = cam.WorldToScreen(p, w, h, out bool front);
        if (!front)
            return;
        var label = _s.SelectedInstance >= 0 ? $"{sel.Name} [{_s.SelectedInstance}]" : sel.Name;
        var pos = ImageRect.Min + s + new Vector2(-ImGui.CalcTextSize(label).X * 0.5f, -26);
        if (!ImageRect.Contains(pos))
            return;
        var dl = ImGui.GetWindowDrawList();
        var sz = ImGui.CalcTextSize(label);
        dl.AddRectFilled(pos - new Vector2(5, 2), pos + sz + new Vector2(5, 2), EditorTheme.U32(new Vector4(0.06f, 0.07f, 0.09f, 0.78f)), 3);
        dl.AddText(pos, EditorTheme.U32(EditorTheme.Selection), label);
    }

    private void DrawOverlayHud()
    {
        var dl = ImGui.GetWindowDrawList();
        var r = ImageRect;
        string mode = UsingGameCamera ? (GameInputMode ? (GameHasKeyboard ? "game input (keyboard + mouse)" : GameHasMouse ? "game input (mouse)" : "game input — click to focus") : "game camera · editing")
                                      : TopDown ? "editor camera · top" : "editor camera";
        if (_s.PlayState == EditorPlayState.Edit)
            mode = (UsingGameCamera ? "game camera" : TopDown ? "editor camera · top" : "editor camera") + " · EDITING (scripts off)";
        if (Shading != ViewShading.Lit)
            mode += $" · {Shading.ToString().ToLowerInvariant()}";
        if (!_s.Playing)
            mode += " · PAUSED";
        var sz = ImGui.CalcTextSize(mode);
        var p = new Vector2(r.X + r.W - sz.X - 12, r.Y + r.H - sz.Y - 8);
        dl.AddRectFilled(p - new Vector2(6, 3), p + sz + new Vector2(6, 3), EditorTheme.U32(new Vector4(0.06f, 0.07f, 0.09f, 0.7f)), 3);
        dl.AddText(p, EditorTheme.U32(_s.Playing ? EditorTheme.TextDim : EditorTheme.Warn), mode);
        if (!_s.Playing)
            dl.AddRect(r.Min + new Vector2(1, 1), r.Max - new Vector2(1, 1), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.Warn, 0.5f)), 0, ImDrawFlags.None, 2f);
        else if (GameHasKeyboard)
            dl.AddRect(r.Min + new Vector2(1, 1), r.Max - new Vector2(1, 1), EditorTheme.U32(EditorTheme.WithAlpha(EditorTheme.Accent, 0.55f)), 0, ImDrawFlags.None, 1.5f);
    }

    // ═════════════════════════════════════════════════════════════════════
    //  state
    // ═════════════════════════════════════════════════════════════════════

    internal JsonObject Save() => new()
    {
        ["gameCamera"] = UsingGameCamera,
        ["target"] = new JsonArray(Target.X, Target.Y, Target.Z),
        ["yaw"] = Yaw,
        ["pitch"] = Pitch,
        ["distance"] = Distance,
        ["topDown"] = TopDown,
        ["fov"] = EditorCamera.FieldOfView,
        ["gizmo"] = Gizmo.Mode.ToString(),
        ["local"] = Gizmo.Local,
        ["selectMode"] = _editorSelectMode,
        ["camInit"] = _camInit,
    };

    internal void Restore(JsonObject o)
    {
        try
        {
            if (o["target"] is JsonArray t && t.Count == 3)
                Target = new Vector3(t[0]!.GetValue<float>(), t[1]!.GetValue<float>(), t[2]!.GetValue<float>());
            Yaw = o["yaw"]?.GetValue<float>() ?? Yaw;
            Pitch = o["pitch"]?.GetValue<float>() ?? Pitch;
            Distance = o["distance"]?.GetValue<float>() ?? Distance;
            TopDown = o["topDown"]?.GetValue<bool>() ?? false;
            if (o["fov"]?.GetValue<float>() is float fov and > 0.05f)
                EditorCamera.FieldOfView = fov;
            if (Enum.TryParse<GizmoMode>(o["gizmo"]?.GetValue<string>(), out var gm))
                Gizmo.Mode = gm;
            Gizmo.Local = o["local"]?.GetValue<bool>() ?? false;
            _editorSelectMode = o["selectMode"]?.GetValue<bool>() ?? false;
            _camInit = o["camInit"]?.GetValue<bool>() ?? false;
            UsingGameCamera = o["gameCamera"]?.GetValue<bool>() ?? true;
            if (!UsingGameCamera)
            {
                _camInit = true;
                ApplyEditorCamera();
            }
        }
        catch { }
    }

    public void Dispose()
    {
        try
        {
            _overlays.Dispose();
            if (Fbo != 0)
            {
                Gl.DeleteFramebuffer(Fbo);
                Gl.DeleteTexture(ColorTex);
                Gl.DeleteRenderbuffer(_depthRb);
                Fbo = 0;
            }
            if (_heldFbo != 0)
            {
                Gl.DeleteFramebuffer(_heldFbo);
                Gl.DeleteTexture(_heldTex);
                _heldFbo = 0;
            }
        }
        catch { }
    }
}

/// <summary>Finds somewhere to look at for a plain object: <see cref="IInspectable"/>, a node it references, or a
/// Vector3 position-like member.</summary>
public static class ObjectFocus
{
    public static bool TryFocus(object o, out Vector3 p)
    {
        p = default;
        if (o is Vector3 v0)
        {
            p = v0;
            return true;
        }
        if (o is IInspectorExtras { InspectorFocus: { } f })
        {
            p = f;
            return true;
        }
        if (o is IInspectable { InspectorNode: { } n })
        {
            p = n.WorldMatrix.Translation;
            return true;
        }
        if (o is SimObject so)
        {
            p = so.WorldMatrix.Translation;
            return true;
        }
        if (Inspectables.IsInspectable(o.GetType()) && Inspectables.FindNode(o, EditorShell.Current?.World.Scene.Tree) is { } linked)
        {
            p = linked.WorldMatrix.Translation;
            return true;
        }
        double? x = null, y = null, z = null;
        foreach (var m in MemberCache.For(o.GetType()))
        {
            if (!m.IsPlain)
                continue;
            object? v;
            try
            {
                v = m.Get(o);
            }
            catch { continue; }
            if (v is Vector3 v3 && m.Name is "Position" or "Pos" or "position" or "pos" or "WorldPosition" or "Location")
            {
                p = v3;
                return true;
            }
            if (v is SimObject node && m.Name is "Root" or "Node" or "View" or "Object" or "Obj")
            {
                p = node.WorldMatrix.Translation;
                return true;
            }
            if (v is float or double or int && m.Name is "X" or "x")
                x = Convert.ToDouble(v);
            else if (v is float or double or int && m.Name is "Y" or "y")
                y = Convert.ToDouble(v);
            else if (v is float or double or int && m.Name is "Z" or "z")
                z = Convert.ToDouble(v);
        }
        if (x != null && z != null)
        {
            p = new Vector3((float)x, (float)(y ?? 0), (float)z);
            return true;
        }   // tile/world coords of a 2D-sim entity
        if (NodeOf(o) is { } n2)
        {
            p = n2.WorldMatrix.Translation;
            return true;
        }
        return false;
    }

    /// <summary>The node that shows <paramref name="o"/>: <see cref="IInspectable.InspectorNode"/>, a node member (one or two
    /// levels down: <c>entry.View.Root</c>), or — once the owners index is built — an object under the same key in
    /// another map that holds one (Character at World.Chars[42] → Views._chars[42].View.Root).</summary>
    public static SimObject? NodeOf(object o)
    {
        if (o is IInspectable { InspectorNode: { } n })
            return n;
        if (Inspectables.IsInspectable(o.GetType()) && Inspectables.FindNode(o, EditorShell.Current?.World.Scene.Tree) is { } linked)
            return linked;
        if (NodeIn(o, 2) is { } direct)
            return direct;
        var refs = EditorShell.Current?.Refs;
        if (refs is not { Built: true })
            return null;
        // the object's own id (Id / ID / Uid) as a key in other maps: World.Chars[42] ↔ Views._chars[42]
        foreach (var m in MemberCache.For(o.GetType()))
        {
            if (!m.IsPlain || m.Name is not ("Id" or "ID" or "Uid" or "id"))
                continue;
            object? idv;
            try
            {
                idv = m.Get(o);
            }
            catch { continue; }
            if (idv is not (int or long or string))
                continue;
            var key = idv is string str ? $"\"{str}\"" : idv.ToString()!;
            foreach (var (_, v) in refs.ByKey(key, o))
                if (NodeIn(v, 2) is { } viaId)
                    return viaId;
        }
        if (refs.PathOf(o) is { } path)
            foreach (var (_, v) in refs.RelatedByKey(path, o))
                if (NodeIn(v, 2) is { } viaKey)
                    return viaKey;
        return null;
    }

    private static SimObject? NodeIn(object o, int depth)
    {
        if (o is SimObject so)
            return so;
        if (depth <= 0 || o is string || o.GetType().IsPrimitive || o is System.Collections.IEnumerable)
            return null;
        var members = MemberCache.For(o.GetType());
        foreach (var m in members)
        {
            // a SimObject-typed member is read even if it is a computed property (a getter returning a node is cheap)
            if (m.Type != typeof(SimObject) && (!m.IsPlain || m.Type.IsPrimitive))
                continue;
            try
            {
                if (m.Get(o) is SimObject s)
                    return s;
            }
            catch { }
        }
        if (depth > 1)
            foreach (var m in members)
            {
                if (!m.IsPlain || m.Type.IsValueType || m.Type == typeof(string))
                    continue;
                object? v;
                try
                {
                    v = m.Get(o);
                }
                catch { continue; }
                if (v != null && !ReferenceEquals(v, o) && v.GetType().Assembly != typeof(SimObject).Assembly && NodeIn(v, depth - 1) is { } deep)
                    return deep;
            }
        return null;
    }
}

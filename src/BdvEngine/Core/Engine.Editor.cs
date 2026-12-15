using System.Numerics;
using ImGuiNET;
using Silk.NET.Maths;
using Silk.NET.OpenGL;
using Silk.NET.Windowing;

namespace BdvEngine;

// [editor] The engine side of the docked editor. The editor itself is the opt-in BdvEngine.Editor plugin
// (Editor/EngineEditor.cs, an IEngineEditor). Every hook in Core/Engine.cs and Dev/Engine.Live.cs is one call into
// this file, and each returns at once when there is no editor plugin or the editor is off:
//   OnLoad      → EditorLoad()              the plugin makes the shell when the editor is on (F1 / --editor / host)
//   OnUpdate    → EditorUpdate(delta)       the shell runs 0..n game ticks (play / pause / step / time scale)
//   TickGame    → EditorViewportSize()      the game's viewport is the Viewport panel
//   OnRender    → EditorRender(...)         game → the Viewport panel's texture, then the editor UI on top
//   after ImGui → EditorAfterImGui()        font atlas rebuilds between frames (the editor's or the F12 console's)
//   shutdown    → EditorShutdown()          layout + editor state saved (to the live host across reloads)
//   RunHosted   → EditorHostedSize(), EditorRpc()   the editor host's window size; /editor/* HTTP endpoints
// What stays here touches the engine's own render target and ImGui controller (hosted window size, font rebuilds).
public sealed partial class Engine
{
    private IEngineEditor? _editorPlugin;
    private bool _editorPluginMade;

    /// <summary>The editor side of this engine (null: no editor plugin). Made on first use: cheap until F1.</summary>
    internal IEngineEditor? EditorPlugin
    {
        get
        {
            if (!_editorPluginMade)
            {
                _editorPluginMade = true;
                _editorPlugin = EditorHooks.CreateForEngine?.Invoke(this);
            }
            return _editorPlugin;
        }
    }

    // ── accessors for the editor plugin ──
    internal World EditorWorld => _world;
    internal Game EditorGame => _game;
    internal EngineConfig EditorConfig => _config;
    internal bool EditorIsHosted => _hosted;
    internal IWindow EditorWindow => _window;
    internal GfxContext EditorContext => _ctx;
    internal void EditorTick(double dt) => TickGame(dt);

    /// <summary>The game's world through a camera, at a size, into the bound framebuffer (the Viewport
    /// panel's).</summary>
    internal void EditorRenderWorld(Camera cam, Vector2D<int> size, Vector2D<int> fb, bool hud) => RenderWorld(cam, size, fb, hud);

    /// <summary>Silk's ImGuiController calls this while it builds the font atlas: when the editor starts open,
    /// its fonts are part of the very first atlas (no rebuild on frame 1).</summary>
    private unsafe void EditorConfigureImGui()
    {
        // never drop an imgui.ini into the working directory (a game's folder)
        ImGui.GetIO().NativePtr->IniFilename = null;
        EditorPlugin?.ConfigureImGui();
    }

    private void EditorLoad() => EditorPlugin?.Load();

    private bool EditorUpdate(double delta) => EditorPlugin?.Update(delta) ?? false;

    private Vector2D<int>? EditorViewportSize() => _editorPlugin?.ViewportSize();

    private bool EditorRender(double delta, Vector2D<int> size, Vector2D<int> fb) => _editorPlugin?.Render(delta, size, fb) ?? false;

    /// <summary>[wave 3 editor] Start the editor's ImGui frame at the window's (or the host target's) size. GL: Silk's
    /// controller (it sizes ImGui from the view it was made with; the hosted view swallows resize events and a
    /// non-hosted offscreen target differs from the window — so it is told the real size every frame). WebGPU:
    /// RhiImGui.</summary>
    internal void EditorImGuiBegin(double delta, Vector2D<int> size, float dpr)
    {
        ImGuiFrameAt = FramesRendered;   // [malleus-procleak] ImGui's frames run: it takes input again
        if (_rhiImgui != null)
        {
            _rhiImgui.NewFrame((float)Math.Max(delta, 1e-5), size.X, size.Y, dpr);
            return;
        }
        var io = ImGui.GetIO();
        if (_hosted || _offscreen)
        {
            ImGuiWindowW?.SetValue(_imgui, size.X);
            ImGuiWindowH?.SetValue(_imgui, size.Y);
        }
        _imgui.Update((float)Math.Max(delta, 1e-5));
        io.DisplaySize = new Vector2(size.X, size.Y);
        io.DisplayFramebufferScale = new Vector2(dpr, dpr);
    }

    /// <summary>[wave 3 editor] End the editor's ImGui frame and draw it over the window / host target.</summary>
    internal void EditorImGuiEnd()
    {
        if (_rhiImgui != null)
        {
            _rhiImgui.Render(_rhiGl!.Encoder, _bbColor!);
            return;
        }
        _imgui.Render();
    }

    /// <summary>The editor host reads the shared surface from another context: hand the GL frame over now.</summary>
    internal void EditorFlushSharedSurface()
    {
        if (_editorSurface != IntPtr.Zero && _wgpu == null)
            _gl.Flush();
    }

    /// <summary>Draw calls of the game's own passes this frame (the editor UI excluded).</summary>
    internal int EditorGameDrawCalls
    {
        get; set;
    }

    // Silk's controller keeps the font texture private; it is rebuilt through its own method.
    private static readonly System.Reflection.MethodInfo? ImGuiRecreateFonts =
        typeof(Silk.NET.OpenGL.Extensions.ImGui.ImGuiController).GetMethod(
            "RecreateFontDeviceTexture",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);

    internal void EditorAfterImGui()
    {
        // the editor's fonts (F1 / --editor), or the F12 overlay console's (a run without the editor's fonts)
        bool editorFontsWanted = _editorPlugin?.FontsWanted ?? false;
        bool consoleFontsWanted = BdvEngine.Dev.DevConsole.FontsWanted;
        bool noImGui = _imgui == null && _rhiImgui == null;
        if ((!editorFontsWanted && !consoleFontsWanted) || noImGui)
            return;
        if (editorFontsWanted)
            _editorPlugin!.FontsWanted = false;
        try
        {
            if (editorFontsWanted)
                _editorPlugin!.ConfigureFonts();
            else if (!BdvEngine.Dev.DevConsole.AddFonts(ImGui.GetIO().DisplayFramebufferScale.X, canRebuild: _rhiImgui != null || ImGuiRecreateFonts != null))
                return;
            if (_rhiImgui != null)
            {
                _rhiImgui.RebuildFontTexture();   // [wave 3 editor] WebGPU
                return;
            }
            ImGuiRecreateFonts?.Invoke(_imgui, null);
        }
        catch (Exception e) { Console.Error.WriteLine($"[{(editorFontsWanted ? "editor" : "console")}] font rebuild failed: {e.Message}"); }
    }

    private void EditorShutdown() => _editorPlugin?.Shutdown();

    // ── live host ────────────────────────────────────────────────────────────

    /// <summary>Under the editor host the run renders the whole editor window: start at the presenter's size.</summary>
    private void EditorHostedSize()
    {
        if (!BdvEngine.Dev.LiveHosting.IsEditorHost)
            return;
        if (EditorPlugin?.HostWindow()?.WindowSize() is not { } ws)
            return;
        _config.Size = new Vector2D<int>(Math.Max(64, ws.W), Math.Max(64, ws.H));
        if (ws.Dpr > 0)
            _hostDpr = ws.Dpr;
    }

    private IntPtr _editorSurface;
    private uint _editorSurfaceTex;
    private bool _editorSurfaceFailed;

    /// <summary>The presenter window was resized (or moved to a screen with another pixel ratio): rebuild the target.
    /// On macOS the target's colour buffer is the host's shared IOSurface (zero-copy present).</summary>
    internal void EditorTrackHostedSize(IEditorHostWindow link, bool editorOpen)
    {
        if (!_offDecided || link.WindowSize() is not { } ws)
            return;
        int w = Math.Max(64, ws.W), h = Math.Max(64, ws.H);
        float dpr = ws.Dpr > 0 ? ws.Dpr : _hostDpr;
        int fbw = Math.Max(1, (int)MathF.Round(w * dpr)), fbh = Math.Max(1, (int)MathF.Round(h * dpr));
        if (_wgpu != null)
        {
            // [wave 3 editor] WebGPU: the back buffer follows the presenter's size (re-created by the next frame).
            // [wave 4] Presented through the host's shared IOSurface as on GL: each frame is copied into it on the GPU
            // (WgpuSharedSurface: a pass + a Metal blit, no readback); readback only when there is none / it is
            // refused.
            var wsurf = _editorSurfaceFailed || _sharedSurface == null ? null : link.SharedSurface();
            bool wuse = wsurf is { } wsf && wsf.W == fbw && wsf.H == fbh;
            bool wsame = w == _offW && h == _offH && Math.Abs(dpr - _hostDpr) < 1e-3f;
            if (wsame && (!wuse || wsurf!.Value.Surface == _editorSurface))
                return;
            _hostDpr = dpr;
            _config.Size = new Vector2D<int>(w, h);
            _offW = w;
            _offH = h;
            _offFbW = fbw;
            _offFbH = fbh;
            _editorSurface = IntPtr.Zero;
            if (wuse && _sharedSurface!.Bind(wsurf!.Value.Surface, fbw, fbh))
                _editorSurface = wsurf.Value.Surface;
            else
            {
                if (wuse)
                    _editorSurfaceFailed = true;
                _sharedSurface?.Bind(IntPtr.Zero, 0, 0);
            }
            // the host shows the surface once it holds a frame (HostedSurfacePublish)
            HostedSurfaceReport(IntPtr.Zero);
            if (!editorOpen)
            {
                try
                {
                    _game.OnResize();
                }
                catch { }
            }
            return;
        }
        var surf = _editorSurfaceFailed ? null : link.SharedSurface();
        bool useSurface = surf is { } sf && sf.W == fbw && sf.H == fbh;
        bool same = w == _offW && h == _offH && Math.Abs(dpr - _hostDpr) < 1e-3f;
        if (same && (!useSurface || surf!.Value.Surface == _editorSurface))
            return;
        _hostDpr = dpr;
        _config.Size = new Vector2D<int>(w, h);
        var gl = _gl;
        if (_offFbo != 0)
        {
            gl.DeleteFramebuffer(_offFbo);
            gl.DeleteRenderbuffer(_offDepth);
            if (_offColor != 0)
                gl.DeleteRenderbuffer(_offColor);
            if (_editorSurfaceTex != 0)
                gl.DeleteTexture(_editorSurfaceTex);
            _offColor = 0;
            _editorSurfaceTex = 0;
        }
        _offW = w;
        _offH = h;
        _offFbW = fbw;
        _offFbH = fbh;
        _offFbo = gl.GenFramebuffer();
        gl.BindFramebuffer(FramebufferTarget.Framebuffer, _offFbo);
        _editorSurface = IntPtr.Zero;
        if (useSurface && SharedSurfaceGl.Bind(gl, surf!.Value.Surface, fbw, fbh, out var tex))
        {
            _editorSurfaceTex = tex;
            _editorSurface = surf.Value.Surface;
        }
        else
        {
            if (useSurface)
                _editorSurfaceFailed = true;
            _offColor = gl.GenRenderbuffer();
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _offColor);
            gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.Rgba8, (uint)_offFbW, (uint)_offFbH);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _offColor);
        }
        _offDepth = gl.GenRenderbuffer();
        gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _offDepth);
        gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.Depth24Stencil8, (uint)_offFbW, (uint)_offFbH);
        gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.DepthStencilAttachment, RenderbufferTarget.Renderbuffer, _offDepth);
        var status = gl.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != GLEnum.FramebufferComplete && _editorSurface != IntPtr.Zero)
        {
            // the IOSurface texture is not renderable here: fall back to a plain renderbuffer
            Console.Error.WriteLine($"[editor] shared surface framebuffer incomplete ({status}) — presenting by readback");
            _editorSurfaceFailed = true;
            gl.DeleteTexture(_editorSurfaceTex);
            _editorSurfaceTex = 0;
            _editorSurface = IntPtr.Zero;
            _offColor = gl.GenRenderbuffer();
            gl.BindRenderbuffer(RenderbufferTarget.Renderbuffer, _offColor);
            gl.RenderbufferStorage(RenderbufferTarget.Renderbuffer, InternalFormat.Rgba8, (uint)_offFbW, (uint)_offFbH);
            gl.FramebufferRenderbuffer(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0, RenderbufferTarget.Renderbuffer, _offColor);
        }
        link.SurfaceBound(_editorSurface);
        Gfx.DefaultFramebuffer = _offFbo;
        if (!editorOpen)
        {
            try
            {
                _game.OnResize();
            }
            catch { }
        }
    }

    /// <summary>The /editor/* handler handed to the live host (null when this run has no editor).</summary>
    private Func<string, IDictionary<string, string>, string>? EditorRpc() => _editorPlugin?.Rpc();
}

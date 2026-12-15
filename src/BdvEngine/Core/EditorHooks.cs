using ImGuiNET;
using Silk.NET.Maths;

namespace BdvEngine;

/// <summary>
/// Every place where the core engine calls into the opt-in editor plugin (BdvEngine.Editor: the docked editor, F1, the
/// editor host's /editor/* API, saved inspector edits). The plugin sets these when it loads (Editor/EditorPlugin.cs). A
/// game without the plugin has no editor, so the hooks stay null and core code skips them.
/// </summary>
internal static class EditorHooks
{
    /// <summary>Makes the editor side of an engine (null: no editor plugin, F1 does nothing).</summary>
    internal static Func<Engine, IEngineEditor>? CreateForEngine;

    /// <summary>A docked editor exists in this run (open or closed): the status endpoint's /editor/* has someone to
    /// ask.</summary>
    internal static Func<bool>? EditorRunning;

    /// <summary>An /editor/* request of the status endpoint, answered on the main thread (null: no editor in this
    /// run).</summary>
    internal static Func<string, IDictionary<string, string>, string?>? EditorRequest;

    /// <summary>The docked editor is open (the F12 console then leaves keys to the editor's panels).</summary>
    internal static Func<bool>? EditorOpen;

    /// <summary>The editor's fonts, once in the ImGui atlas (the F12 console draws with them; null: not
    /// loaded).</summary>
    internal static Func<(ImFontPtr mono, ImFontPtr small)?>? EditorFonts;

    /// <summary>Open a file at a line in the user's code editor (the editor's settings); returns an error or
    /// null.</summary>
    internal static Func<string, int, int, string?>? OpenInCodeEditor;

    // ── saved inspector edits (editor/overrides.json): the project's authoring overrides ──

    /// <summary>The engine loaded: read the project's saved overrides (the sketch file of a Sketch.Run program, or
    /// null).</summary>
    internal static Action<string?>? InitOverrides;

    /// <summary>Nodes built since the last call get their saved values (every update, before and after the game
    /// ticks).</summary>
    internal static Action<World>? PumpOverrides;
}

/// <summary>
/// The editor side of one <see cref="Engine"/> (BdvEngine.Editor's <c>EngineEditor</c>). Each member is one hook of the
/// frame (Core/Engine.Editor.cs calls them) and returns at once when the editor is off.
/// </summary>
internal interface IEngineEditor
{
    /// <summary>The ImGui font atlas is being built: when the editor starts open, its fonts join the first
    /// atlas.</summary>
    void ConfigureImGui();

    /// <summary>The engine loaded: create the editor when it is available (F1 / --editor / the editor host).</summary>
    void Load();

    /// <summary>The update: false when the editor is closed (the game ticks as usual); true when it ran 0..n game
    /// ticks.</summary>
    bool Update(double delta);

    /// <summary>The size the game renders at while the editor shows it in its Viewport panel (null: editor
    /// closed).</summary>
    Vector2D<int>? ViewportSize();

    /// <summary>The render: false when the editor is closed; true when it drew the game into its panel and
    /// itself.</summary>
    bool Render(double delta, Vector2D<int> size, Vector2D<int> framebuffer);

    /// <summary>The editor asked for its fonts (the engine clears it once it rebuilds the atlas with them).</summary>
    bool FontsWanted
    {
        get; set;
    }

    /// <summary>Put the editor's fonts into the ImGui atlas (before the font texture is rebuilt).</summary>
    void ConfigureFonts();

    /// <summary>The window closes or the run unloads: the layout and editor state are saved.</summary>
    void Shutdown();

    /// <summary>The editor host's window (null: not hosted by an editor host).</summary>
    IEditorHostWindow? HostWindow();

    /// <summary>The /editor/* handler handed to the live host (null when this run has no editor).</summary>
    Func<string, IDictionary<string, string>, string>? Rpc();

    /// <summary>The scene editor's own drawing over the game (F1's legacy overlay).</summary>
    void DrawSceneEditor(World world, int width, int height);

    /// <summary>The gizmo is being dragged (gameplay does not get the mouse).</summary>
    bool IsManipulating
    {
        get;
    }

    /// <summary>The editor is open (the stats overlay moves out of the inspector's corner).</summary>
    bool Visible
    {
        get;
    }
}

/// <summary>The editor host's window as the engine's render target sees it (BdvEngine.Editor's
/// <c>EditorHostLink</c>).</summary>
internal interface IEditorHostWindow
{
    /// <summary>The editor window's size in points and its pixel ratio (null: unknown yet).</summary>
    (int W, int H, float Dpr)? WindowSize();

    /// <summary>macOS: the host's shared IOSurface for the window's pixels (null: none, present by readback).</summary>
    (IntPtr Surface, int W, int H)? SharedSurface();

    /// <summary>Tell the host which surface the run now renders into (IntPtr.Zero: none).</summary>
    void SurfaceBound(IntPtr surface);
}

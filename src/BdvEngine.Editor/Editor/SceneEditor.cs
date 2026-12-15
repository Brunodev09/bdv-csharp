using BdvEngine.Editor;

namespace BdvEngine;

/// <summary>
/// The in-game editor's original API (F1), kept for code and sketches that drive it — now a thin facade over the
/// docked <see cref="EditorShell"/> (Editor/EditorShell.cs): F1 opens the full editor (Scene tree, Viewport, Inspector,
/// Console, Source, …) in any game whose <see cref="EngineConfig.Editor"/> is on; <c>--editor</c> opens it at
/// start; <c>tools/bdv-editor &lt;project&gt;</c> adds hot reload. See docs/EDITOR.md.
/// </summary>
public sealed class SceneEditor
{
    private readonly Engine _engine;
    private EditorShell _shell => _engine.EnsureEditorShell();

    /// <summary>The editor hosted by the running engine, or null when it's disabled.
    /// (<c>SceneEditor.Active?.Select(node)</c>.)</summary>
    public static SceneEditor? Active
    {
        get; internal set;
    }

    internal SceneEditor(Engine engine) => _engine = engine;

    /// <summary>The docked editor behind this facade.</summary>
    public EditorShell Shell => _shell;

    /// <summary>The editor is showing (F1 toggles it).</summary>
    public bool Visible
    {
        get => _engine.EditorShell?.Active ?? false;
        set
        {
            if (value)
                _shell.Activate();
            else
                _shell.Deactivate();
        }
    }

    public SimObject? Selected => _engine.EditorShell?.Selected;

    /// <summary>True when the process was launched with <c>--editor</c>: open the editor at start.</summary>
    public static bool RequestedOnCommandLine
        => Array.IndexOf(BdvEngine.Dev.LiveHosting.CommandLineArgs(), "--editor") >= 0;

    /// <summary>Select a node from code — the inspector jumps to it, same as clicking it.</summary>
    public void Select(SimObject? o) => _shell.Select(o);

    /// <summary>Where Save writes (defaults to the scene file last loaded with <see cref="World.LoadScene"/>).</summary>
    public string ScenePath = "";

    /// <summary>Write the live scene to <see cref="ScenePath"/> (or the loaded scene) — the Save action.</summary>
    public bool Save(World world)
    {
        var path = string.IsNullOrWhiteSpace(ScenePath) ? world.LoadedScenePath : ScenePath;
        return _shell.SaveScene(path);
    }

    /// <summary>Duplicate the selected node (undoable); returns the copy.</summary>
    public SimObject? Duplicate(World world) => _shell.DuplicateSelected();

    /// <summary>True while a gizmo handle is being dragged.</summary>
    public bool IsManipulating => _engine.EditorShell?.Viewport.Gizmo.Dragging ?? false;

    /// <summary>Called by the engine every frame; the docked editor draws itself (F1 is polled by the engine).</summary>
    public void Draw(World world, int vw, int vh)
    {
    }
}

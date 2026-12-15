using BdvEngine.Editor;

namespace BdvEngine;

/// <summary>The editor's members of <see cref="Engine"/> (the editor is the opt-in BdvEngine.Editor plugin).</summary>
public static class EngineEditorExtensions
{
    extension(Engine engine)
    {
        /// <summary>The docked editor of this run (null when the editor is disabled).</summary>
        public EditorShell? EditorShell => (engine.EditorPlugin as EngineEditor)?.Shell;

        /// <summary>The in-game scene editor (F1), or null when <see cref="EngineConfig.Editor"/> is false.</summary>
        public SceneEditor? Editor => (engine.EditorPlugin as EngineEditor)?.CurrentSceneEditor;
    }

    /// <summary>The shell, created on first use (F1, or code calling <see cref="SceneEditor"/>).</summary>
    internal static EditorShell EnsureEditorShell(this Engine engine)
        => ((EngineEditor)engine.EditorPlugin!).EnsureShell();

    /// <summary>Called by the shell when it opens (F1) and its fonts are not in the atlas yet.</summary>
    internal static void EditorRequestFonts(this Engine engine)
    {
        if (engine.EditorPlugin is EngineEditor editor)
            editor.FontsWanted = true;
    }
}

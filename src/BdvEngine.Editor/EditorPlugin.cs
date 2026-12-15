using System.Runtime.CompilerServices;
using BdvEngine.Editor;

namespace BdvEngine;

/// <summary>
/// The editor plugin's entry point. The engine loads this assembly when it starts (core: Core/EnginePlugins.cs) and
/// this initializer plugs the docked editor into the core engine: <see cref="EditorHooks"/>, and the scene graph's
/// creation-site and saved-override hooks.
/// </summary>
internal static class EditorPlugin
{
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2255",
        Justification = "A plugin's entry point: the engine loads this assembly and runs it (Core/EnginePlugins.cs).")]
    internal static void Install()
    {
        // [editor-save] the line of code that made each node, component and material; saved inspector edits
        EngineHooks.NodeCreated = node => CreationSites.Track(node);
        CoreHooks.TrackObject = CreationSites.TrackObject;
        EngineHooks.ComponentAdded = node =>
        {
            if (AuthoringOverrides.Active)
                AuthoringOverrides.OnComponentAdded(node);
        };
        EngineHooks.SubtreeEntered = node =>
        {
            if (AuthoringOverrides.Active)
                AuthoringOverrides.OnSubtreeEntered(node);
        };
        EditorHooks.InitOverrides = sketchFile => AuthoringOverrides.Init(sketchFile);
        EditorHooks.PumpOverrides = world => AuthoringOverrides.Pump(world);

        // the docked editor (F1 / --editor / the editor host) and what the F12 console borrows from it
        EditorHooks.CreateForEngine = engine => new EngineEditor(engine);
        EditorHooks.EditorOpen = () => EditorShell.Current is { Active: true };
        EditorHooks.EditorRunning = () => EditorShell.Current != null;
        EditorHooks.EditorRequest = (command, query) => EditorShell.Current?.Api.Handle(command, query);
        EditorHooks.EditorFonts = () => EditorTheme.FontsLoaded ? (EditorTheme.MonoFont, EditorTheme.SmallFont) : null;
        EditorHooks.OpenInCodeEditor = (file, line, column)
            => EditorSettings.Load().OpenInCodeEditor(file, line, column);
    }
}

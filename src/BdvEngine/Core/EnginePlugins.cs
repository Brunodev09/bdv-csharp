using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace BdvEngine;

/// <summary>
/// The engine's opt-in plugins: BdvEngine.WebCompat (DOM, three.js, Web Audio, JS, WASM, npm, terminal) and
/// BdvEngine.Editor (the docked editor). A game opts in by referencing the plugin's project; its DLL then ships next
/// to the engine's. The game's own code may never touch a plugin type (a TypeScript game, a game that only wants F1),
/// and .NET runs a module initializer only once its assembly loads, so the engine loads the plugins it can find when
/// it starts (<see cref="CoreHooks"/>' module initializer) and runs their initializers, which set
/// <see cref="WebHooks"/> and <see cref="EditorHooks"/>.
/// </summary>
internal static class EnginePlugins
{
    /// <summary>In load order: the editor's initializer may use the web plugin's hooks.</summary>
    private static readonly string[] KnownPlugins = { "BdvEngine.WebCompat", "BdvEngine.Editor" };

    /// <summary>The plugins found and started in this load context.</summary>
    internal static IReadOnlyList<string> Loaded => _loaded;
    private static readonly List<string> _loaded = new();

    internal static void LoadInstalled()
    {
        // the engine's own load context: a live-host run (its own collectible context) finds the run's copies
        var engineContext = AssemblyLoadContext.GetLoadContext(typeof(EnginePlugins).Assembly)
            ?? AssemblyLoadContext.Default;
        foreach (var name in KnownPlugins)
        {
            Assembly plugin;
            try
            {
                plugin = engineContext.LoadFromAssemblyName(new AssemblyName(name));
            }
            catch (FileNotFoundException)
            {
                continue;   // not referenced by this game
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"[engine] plugin {name} not loaded: {e.Message}");
                continue;
            }
            RuntimeHelpers.RunModuleConstructor(plugin.ManifestModule.ModuleHandle);
            _loaded.Add(name);
        }
    }
}
